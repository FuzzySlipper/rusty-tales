using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Definitions;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;
using Xunit;

namespace RustyTales.Tests;

/// <summary>Timed motion and action-phase choreography (#11562): body figures, timed_action fx cues, and the tweens a real-time area starts.</summary>
public sealed class TacticalChoreographyTests
{
    private static string Delve => Path.Combine(Rules.FixturesRoot, "test-delve");

    [Fact]
    public void ATimedActionCueAndABodyFigureBindOverTheFixtureRules()
    {
        using TempModules temp = new();
        WriteCampaign(temp, """
        [
          { "type": "fx_cue", "id": "slash_cue", "timed_action": "tactics-rules:slash",
            "windup": { "fx": "test-art:pixel_slash_sparks", "socket": "hand_r" },
            "commit": { "lunge": 0.25, "sound": "test-art:weapon_swing" },
            "effect": { "fx": "test-art:pixel_slash_sparks", "forward": 0.5, "decal_duration": 0 } },
          { "type": "figure", "id": "skeleton_body", "body": "tactics-rules:skeleton", "sprite": "test-art:skeleton" }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(temp.Root, "camp"), [temp.Root, TacticsMovementTests.Fixtures, .. Rules.TestSearchPaths]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition slash = rules.Definitions.Single(definition => definition.QualifiedId == "tactics-rules:slash");
        Assert.Equal("camp:slash_cue", rules.TimedActionFxCues[slash].QualifiedId);
        Definition skeleton = rules.Definitions.Single(definition => definition.QualifiedId == "tactics-rules:skeleton");
        Assert.Equal("test-art:skeleton", rules.Figures[skeleton].QualifiedId);
    }

    [Fact]
    public void TimedActionCuesRefuseCombatPhasesEmptyBeatsAndASecondCue()
    {
        using TempModules temp = new();
        WriteCampaign(temp, """
        [
          { "type": "fx_cue", "id": "with_impact", "timed_action": "tactics-rules:slash", "impact": { "duration": 0.2 }, "windup": { "fx": "test-art:pixel_slash_sparks" } },
          { "type": "fx_cue", "id": "again", "timed_action": "tactics-rules:slash", "effect": { "fx": "test-art:pixel_slash_sparks" } },
          { "type": "fx_cue", "id": "no_beats", "timed_action": "tactics-rules:bash" },
          { "type": "fx_cue", "id": "silent", "timed_action": "tactics-rules:parry", "effect": { "socket": "hand_r" }, "recovery": { "lunge": 1.5 } },
          { "type": "fx_cue", "id": "beat_on_combat", "defaults": true, "commit": { "fx": "test-art:pixel_slash_sparks" } },
          { "type": "figure", "id": "no_sprite", "body": "tactics-rules:rat" }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(temp.Root, "camp"), [temp.Root, TacticsMovementTests.Fixtures, .. Rules.TestSearchPaths]);
        Assert.Contains(set.Diagnostics, d => d.Rule == "fx_cue.phase" && d.JsonPath!.EndsWith(".impact", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "fx_cue.duplicate" && d.Message.Contains("tactics-rules:slash"));
        Assert.Contains(set.Diagnostics, d => d.Rule == "fx_cue.empty" && d.Message.Contains("at least one beat"));
        Assert.Contains(set.Diagnostics, d => d.Rule == "fx_cue.empty" && d.JsonPath!.EndsWith(".effect", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "fx_cue.lunge" && d.JsonPath!.EndsWith(".recovery.lunge", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "fx_cue.phase" && d.JsonPath!.EndsWith(".commit", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Message.Contains("body") && d.Message.Contains("\"sprite\""));
    }

    [Fact]
    public void TheSchemaDescribesTimedActionBeatsAndBodyFigures()
    {
        DefinitionType cue = DefinitionTypes.Find("fx_cue")!;
        foreach (string field in new[] { "timed_action", "windup", "commit", "effect", "recovery", "hit" })
        {
            Assert.Contains(cue.Fields, f => f.Name == field);
        }

        Assert.Contains(DefinitionTypes.Find("figure")!.Fields, f => f.Name == "body");
    }

    [Fact]
    public void TheDelveGalleryBindsTheSentinelAndItsSmash()
    {
        ModuleSet delve = ModuleLoader.Load(Delve, Rules.TestSearchPaths);
        Assert.Empty(delve.Diagnostics);
        RuleSet rules = delve.Rules!;
        Definition smash = rules.Definitions.Single(definition => definition.QualifiedId == "test-delve:smash");
        Assert.True(rules.TimedActionFxCues[smash].Json.TryGetProperty("effect", out _));
        Definition sentinel = rules.Definitions.Single(definition => definition.QualifiedId == "test-delve:sentinel");
        Assert.Equal("test-rig-art:clockwork_sentinel", rules.Figures[sentinel].QualifiedId);
    }

    [OptionalSiblingRepoFact("tales-shorts", "modules/wizardry-delve/module.json")]
    public void TheGalleryPlaysStepsPatrolsAndASmashOnTheClock()
    {
        using TempModules scratch = new();
        string shortsModules = Rules.TalesShortsModulesRoot;
        Golden.VerifyAt(
            Path.Combine(Rules.TalesShortsRoot, "golden", "delve-gallery.txt"),
            CliTranscript.Run(scratch.Root,
                ["play", "--campaign", Path.Combine(shortsModules, "wizardry-delve"), "--modules", shortsModules, "--seed", "7", "--script", Path.Combine(Rules.TalesShortsRoot, "scripts", "delve-gallery.script")]));
    }

    [Fact]
    public void ABodyStandsOnItsSlotsAndLooksItsWay()
    {
        SlotLayout quad = new("quad", [new("nw", -0.25, -0.25), new("ne", 0.25, -0.25), new("sw", -0.25, 0.25), new("se", 0.25, 0.25)], []);
        TacticalFigures.Pose west = TacticalFigures.Place(quad, 2, 3, ["nw", "sw"], Core.Campaigns.Facing.East, (x, z) => 0.5f);
        Assert.Equal(2.25f, west.Ground.X, 4);
        Assert.Equal(3.5f, west.Ground.Z, 4);
        Assert.Equal(0.5f, west.Ground.Y, 4);
        Assert.Equal(MathF.PI / 2f, west.Yaw, 4);

        TacticalFigures.Pose whole = TacticalFigures.Place(SlotLayout.Single, 0, 0, ["cell"], Core.Campaigns.Facing.North, (x, z) => 0f);
        Assert.Equal(0.5f, whole.Ground.X, 4);
        Assert.Equal(MathF.PI, whole.Yaw, 4);
    }

    [Fact]
    public void AStepInTheGalleryStartsAWorldTweenOverItsLength()
    {
        using TempModules scratch = new();
        // A copy of the delve whose smash leans in as it winds up, and whose bolt leaves a
        // decal that stays while the area shows, so cutting short and leaving can be checked.
        string delve = Path.Combine(scratch.Root, "test-delve");
        CopyDirectory(Delve, delve);
        string gallery = File.ReadAllText(Path.Combine(delve, "gallery.json"));
        gallery = gallery
            .Replace("\"windup\": { \"fx\": \"test-rig-art:smite_cast\", \"socket\": \"hand_r\" },\n    \"commit\": { \"lunge\": 0.3 }",
                "\"windup\": { \"fx\": \"test-rig-art:smite_cast\", \"socket\": \"hand_r\", \"lunge\": 0.2 },\n    \"commit\": { \"lunge\": 0.3 }", StringComparison.Ordinal)
            .Replace("\"hit\": { \"fx\": \"test-rig-art:melee_hit_sparks\" }", "\"hit\": { \"fx\": \"test-rig-art:smite_impact\", \"decal_duration\": 0 }", StringComparison.Ordinal);
        Assert.Contains("\"lunge\": 0.2", gallery);
        Assert.Contains("smite_impact", gallery);
        // Nobody lives here: a resident's sprite advances only inside a product update, which this host doesn't run.
        JsonNode definitions = JsonNode.Parse(gallery)!;
        Assert.True(definitions.AsArray().Single(definition => (string?)definition!["type"] == "area")!.AsObject().Remove("characters"));
        File.WriteAllText(Path.Combine(delve, "gallery.json"), definitions.ToJsonString());
        List<string> containers = new[] { Rules.TestModulePath("wizardry-rules"), Rules.TestModulePath("test-rig-art"), delve }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(Rules.GameContentRoot, "vdtm.wgsl")),
                // The ossuary, where the way down begins, has walls whose voxels differ in tone.
                ["voxel_tones.wgsl"] = File.ReadAllBytes(Path.Combine(Rules.GameContentRoot, "voxel_tones.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string bundle = session.Campaigns.Single(campaign => campaign.Bundle.Contains("test-delve", StringComparison.Ordinal)).Bundle;
            GameCommands.Run(session, engine, JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "7" })).RootElement);
            session.Begin(engine);
            using SceneView view = new(engine, library);
            ulong step = 0;
            void Update(uint steps)
            {
                session.AdvanceClock(engine, steps, 1.0 / 60.0);
                view.Advance(step, steps, 1.0 / 60.0, steps / 60.0);
                step += steps;
                view.Show(session);
                view.Tick();
            }

            foreach (string command in new[] { "right", "forward", "left", "forward", "interact", "forward", "forward", "forward", "forward", "forward", "forward", "interact" })
            {
                session.Execute(engine, command);
            }

            // Two 60 Hz frames: the first clock step (20 ms) sets the gallery's bodies out.
            Update(2);
            IFigure warden = view.Tactical.FigureOf("warden")!;
            Assert.Equal(RendererKinds.RiggedGlb, warden.Kind);

            // The warden steps west: published where it ends, tweened there on world time over its step.
            session.Execute(engine, "step warden west");
            Update(1);
            TweenReadout tween = Assert.Single(view.Tactical.Started, started => started.ObjectId == warden.Objects[0]);
            Assert.InRange(tween.TotalSeconds, 0.69, 0.71);
            Assert.Equal(TweenState.Playing, engine.Tween.Read(tween.Tween).State);

            // The smash leans in over its windup, layered over the step; cutting it short ends the lean.
            session.Execute(engine, "act smash warden");
            Update(1);
            TweenReadout lunge = Assert.Single(view.Tactical.Started, started => warden.Objects.Contains(started.ObjectId));
            Assert.InRange(lunge.TotalSeconds, 0.69, 0.71);
            Assert.Equal(TweenState.Playing, engine.Tween.Read(lunge.Tween).State);
            session.Execute(engine, "interrupt warden");
            Update(1);
            Assert.Empty(view.Tactical.Started);
            Assert.Equal(TweenState.Ended, engine.Tween.Read(lunge.Tween).State);

            // A smash started and cut short within one update never leans at all.
            session.Execute(engine, "act smash warden");
            session.Execute(engine, "interrupt warden");
            Update(1);
            Assert.Empty(view.Tactical.Started);

            // A brass bolt leaves at its effect: the shot is tweened along its flight on world time,
            // a whole number of cells long.
            session.Execute(engine, "act bolt warden");
            Update(36);
            IFigure patrol = view.Tactical.FigureOf("patrol")!;
            TweenReadout shot = Assert.Single(view.Tactical.Started, started => !warden.Objects.Contains(started.ObjectId) && !patrol.Objects.Contains(started.ObjectId));
            Assert.Equal(TweenState.Playing, engine.Tween.Read(shot.Tween).State);
            double cells = shot.TotalSeconds / 0.18;
            Assert.InRange(cells - Math.Round(cells), -0.01, 0.01);

            // It strikes the party: the hit plays, and leaves its decal for as long as the area shows.
            Update(32);
            Assert.Contains(session.Log, line => line.Contains("strikes Roland", StringComparison.Ordinal));
            Assert.True(view.Tactical.FxShowing.Playing > 0);
            Assert.True(view.Tactical.FxShowing.Decals > 0);

            // Climbing back to the ossuary takes all of it away. (Only Show: the ossuary's
            // prefab sprites advance only inside a product update, which this host doesn't run.)
            session.Execute(engine, "interact");
            view.Show(session);
            Assert.Equal((0, 0), view.Tactical.FxShowing);
        });
    }

    private static void WriteCampaign(TempModules temp, string definitions)
    {
        temp.Write("camp/module.json", """
        {
          "format": 1, "id": "camp", "version": "1.0.0", "kind": "extension", "title": "Camp", "provenance": "Test",
          "requires": [ { "id": "tactics-rules", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" } ]
        }
        """);
        temp.Write("camp/cues.json", definitions);
    }
}
