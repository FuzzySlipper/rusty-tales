using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

public sealed class OptionsAndMovementTests
{
    [Fact]
    public void ModuleOptions_ValidatePersistSyncToScriptAndVariable_AndProject()
    {
        using TempModules scratch = new();
        string campDir = WriteOptionsFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        List<string> packs = new[] { "rules", "opts-art", "opts-camp" }
            .Select(dir => EngineContentTests.Pack(Path.Combine(scratch.Root, dir), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;

            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "11" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.NotNull(session.Runner);
            JsonObject proj = SessionProjection.Build(session);
            JsonArray modOpts = Assert.IsType<JsonArray>(proj["moduleOptions"]);
            Assert.Equal(3, modOpts.Count);

            // Toggle a campaign option wired to campaign variable "hardcore_mode".
            using (JsonDocument setToggle = JsonDocument.Parse("""{"action":"module-option","id":"opts-camp:hardcore","value":true}"""))
            {
                GameCommands.Run(session, engine, setToggle.RootElement);
            }

            Assert.True(session.Runner!.State.Variables.TryGetValue("hardcore_mode", out var hcVal) && hcVal.Boolean);

            // Range option wired to script_state "difficulty_scale".
            using (JsonDocument setRange = JsonDocument.Parse("""{"action":"module-option","id":"opts-camp:difficulty_scale","value":1.5}"""))
            {
                GameCommands.Run(session, engine, setRange.RootElement);
            }

            ScriptState scripts = session.Runner.State.Domains.Get(ScriptsSection.Instance);
            Assert.Equal(1.5m, scripts.Of("opts-camp").Fields["difficulty_scale"].GetDecimal());

            // Select option via console command `option`.
            using (JsonDocument consoleOpt = JsonDocument.Parse("""{"action":"console","command":"option music_style classic"}"""))
            {
                GameCommands.Run(session, engine, consoleOpt.RootElement);
            }

            JsonObject projAfter = SessionProjection.Build(session);
            JsonArray optsAfter = Assert.IsType<JsonArray>(projAfter["moduleOptions"]);
            JsonObject musicOpt = optsAfter.OfType<JsonObject>().Single(o => (string?)o["id"] == "music_style");
            Assert.Equal("classic", (string?)musicOpt["value"]);
        });
    }

    [Fact]
    public void JournalVerbosity_QuietsPosePeriodicAndVariableSpamByDefault_AndTogglesOn()
    {
        using TempModules scratch = new();
        string campDir = WriteOptionsFixture(scratch);
        List<string> packs = new[] { "rules", "opts-art", "opts-camp" }
            .Select(dir => EngineContentTests.Pack(Path.Combine(scratch.Root, dir), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;

            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "12" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.False(session.VerboseJournal);
            session.Runner!.SpatialBackend = new EngineSpatialBackend(engine.Spatial);

            // Stepping in continuous 3D emits ContinuousMovedFact -> quiet in default journal!
            int logBeforeMove = session.Log.Count;
            using (JsonDocument stepCmd = JsonDocument.Parse("""{"action":"play","command":"step forward"}"""))
            {
                GameCommands.Run(session, engine, stepCmd.RootElement);
            }

            Assert.DoesNotContain(session.Log, line => line.Contains("Pose ["));
            Assert.Equal(logBeforeMove, session.Log.Count);

            // #11830: Scripted command calling set(...) + op(...) + say(...) shows say(...) and resulting
            // gameplay facts in quiet Journal, while hiding raw script_operation JSON and script_state lines.
            using (JsonDocument blessQuiet = JsonDocument.Parse("""{"action":"play","command":"blessing"}"""))
            {
                GameCommands.Run(session, engine, blessQuiet.RootElement);
            }

            Assert.Contains(session.Log, line => line.Contains("Blessing invoked.", StringComparison.Ordinal));
            Assert.DoesNotContain(session.Log, line => line.Contains("{\"op\":", StringComparison.Ordinal));
            Assert.DoesNotContain(session.Log, line => line.Contains("blessings is now", StringComparison.Ordinal));

            // Headless CampaignRunner fact stream still includes ScriptOperationFact and ScriptStateFact.
            var cliFacts = session.Runner!.Execute("blessing", DeterministicRandom.Shared);
            Assert.Contains(cliFacts, f => f is RustyTales.Sdk.Scripts.ScriptOperationFact);
            Assert.Contains(cliFacts, f => f is RustyTales.Sdk.Scripts.ScriptStateFact);

            // Turn verbose journal ON -> movement pose, script_operation JSON, and script_state now appear in Journal.
            using (JsonDocument verboseOn = JsonDocument.Parse("""{"action":"verbose-journal","verbose":true}"""))
            {
                GameCommands.Run(session, engine, verboseOn.RootElement);
            }

            Assert.True(session.VerboseJournal);
            using (JsonDocument stepCmd2 = JsonDocument.Parse("""{"action":"play","command":"step forward"}"""))
            {
                GameCommands.Run(session, engine, stepCmd2.RootElement);
            }

            Assert.Contains(session.Log, line => line.Contains("Pose ["));

            using (JsonDocument blessVerbose = JsonDocument.Parse("""{"action":"play","command":"blessing"}"""))
            {
                GameCommands.Run(session, engine, blessVerbose.RootElement);
            }

            Assert.Contains(session.Log, line => line.Contains("{\"op\":", StringComparison.Ordinal));
            Assert.Contains(session.Log, line => line.Contains("blessings is now", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void ContinuousMovementMode_SupportsStepStrideAndToggle()
    {
        using TempModules scratch = new();
        string campDir = WriteOptionsFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 13);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            // Campaign defaults movement_mode to "step" with stride 2.0m and turn 30°.
            Assert.Equal("step", ContinuousAreaConfig.ResolveMovementMode(state.Area, campaign));
            Assert.Equal(2.0, ContinuousAreaConfig.ResolveStepStride(state.Area, campaign));
            Assert.Equal(30.0, ContinuousAreaConfig.ResolveTurnStepDegrees(state.Area, campaign));

            WorldPose start = ContinuousWorldDomain.ActivePose(state)!.Value;
            runner.Execute("step forward", DeterministicRandom.Shared);
            WorldPose afterStep = ContinuousWorldDomain.ActivePose(state)!.Value;
            double dist = Math.Sqrt(Math.Pow(afterStep.Point.X - start.Point.X, 2) + Math.Pow(afterStep.Point.Y - start.Point.Y, 2));
            Assert.InRange(dist, 1.4, 2.3);

            // Turn by step increment via alias and toggle movement mode.
            double yawBefore = afterStep.Yaw;
            runner.Execute("right", DeterministicRandom.Shared);
            Assert.Equal(ContinuousAreaConfig.NormalizeYaw(yawBefore + 30.0), ContinuousWorldDomain.ActivePose(state)!.Value.Yaw, 1);

            var toggleFacts = runner.Execute("movement toggle", DeterministicRandom.Shared);
            Assert.Contains(toggleFacts, f => f.Describe().Contains("free"));
            Assert.Equal("free", ContinuousWorldDomain.StateOf(state.Domains).MovementMode);
        });
    }

    private static string WriteOptionsFixture(TempModules scratch)
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");

        scratch.Module("opts-art", "assets");
        string camp = scratch.Module("opts-camp", "campaign", "rules", "opts-art");
        scratch.Write("opts-camp/module.json", """
            {
              "format": 1,
              "id": "opts-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Options Test Campaign",
              "requires": [
                { "id": "rules", "version": ">=0.1.0" },
                { "id": "opts-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/blessing.ts"],
                "state": { "blessings": 0, "difficulty_scale": 1.0 }
              },
              "options": [
                {
                  "id": "music_style",
                  "label": "Music Style",
                  "description": "Choose soundtrack arrangement.",
                  "kind": "select",
                  "default": "orchestral",
                  "choices": [
                    { "value": "orchestral", "label": "Orchestral" },
                    { "value": "classic", "label": "Classic MIDI" }
                  ]
                }
              ]
            }
            """);
        scratch.Write("opts-camp/scripts/blessing.ts", """
            command("blessing", (_words, state) => {
              set("blessings", state.blessings + 1);
              op({ op: "set_variable", variable: "opts-camp:hardcore_mode", value: true });
              say("Blessing invoked.");
            });
            """);
        scratch.Write("opts-camp/scripts/out/blessing.js", """
            command("blessing", function (_words, state) {
              set("blessings", state.blessings + 1);
              op({ op: "set_variable", variable: "opts-camp:hardcore_mode", value: true });
              say("Blessing invoked.");
            });
            """);

        scratch.Write("opts-camp/world.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "rules:c",
                  "levels": [{ "class": "rules:warrior", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hit_points": { "current": 10, "max": 10 } },
                  "balances": { "gold": 10 },
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "variable",
                "id": "hardcore_mode",
                "value_type": "boolean",
                "initial": false
              },
              {
                "type": "area",
                "id": "plaza",
                "name": "Plaza",
                "renderer": "continuous",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [24, 24, 12] },
                  "indoor": false,
                  "walk_speed": 6.0,
                  "geometry": { "floor_z": 0 }
                },
                "entries": { "start": { "at": [4, 4], "pos": [4.0, 4.0, 0.0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Options Campaign",
                "clock": { "mode": "real_time", "step_ms": 50 },
                "start": { "area": "opts-camp:plaza", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "camera": {
                  "movement_mode": "step",
                  "step_stride": 2.0,
                  "turn_step_degrees": 30
                },
                "options": [
                  {
                    "id": "hardcore",
                    "label": "Hardcore Mode",
                    "description": "Enables harder encounters.",
                    "kind": "toggle",
                    "default": false,
                    "variable": "hardcore_mode"
                  },
                  {
                    "id": "difficulty_scale",
                    "label": "Difficulty Scale",
                    "kind": "range",
                    "min": 0.5,
                    "max": 2.0,
                    "step": 0.25,
                    "default": 1.0,
                    "script_state": "difficulty_scale"
                  }
                ]
              }
            ]
            """);
        return camp;
    }
}
