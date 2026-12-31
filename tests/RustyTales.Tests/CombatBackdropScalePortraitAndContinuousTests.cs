using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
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
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Focused coverage for:
/// - #13299: TS <c>set_portrait</c> operation + <c>character(id).portrait</c> handle field
/// - #13294: <c>ContinuousWorldDomain</c> transport speed scaling + conditional surface rules
/// - #13289: <c>combat.field.figure_scale</c> + per-figure <c>combat_scale</c>
/// - #13300: <c>first_person_backdrop: "stage" | "area"</c> live exploration area backdrop in first-person combat
/// </summary>
public sealed class CombatBackdropScalePortraitAndContinuousTests
{
    private static readonly byte[] OneByOneRgbaPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static readonly string SentinelGlb = Path.Combine(Rules.FixturesRoot, "test-rig-art", "models", "clockwork_sentinel.glb");
    private static readonly string ClassicModuleDir = Path.Combine(Rules.RepositoryRoot, "modules", "classic");
    private static readonly string TestArtModuleDir = Path.Combine(Rules.FixturesRoot, "test-art");

    private static (string RulesDir, string ArtDir) WriteMinimalRulesAndArt(TempModules scratch, string prefix)
    {
        string artDir = Path.Combine(scratch.Root, $"{prefix}-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), $$"""
            { "format": 1, "id": "{{prefix}}-art", "kind": "assets", "version": "1.0.0", "title": "Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "p1.png"), OneByOneRgbaPng);
        File.WriteAllBytes(Path.Combine(artDir, "p2.png"), OneByOneRgbaPng);
        Directory.CreateDirectory(Path.Combine(artDir, "models"));
        File.Copy(SentinelGlb, Path.Combine(artDir, "models", "sentinel.glb"));
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "p1", "media": "image", "file": "p1.png" },
              { "type": "asset", "id": "p2", "media": "image", "file": "p2.png" },
              { "type": "asset", "id": "not_picture", "media": "model", "file": "models/sentinel.glb", "figure": { "kind": "rigged_glb", "height": 1 } }
            ]
            """);

        string rulesDir = Path.Combine(scratch.Root, $"{prefix}-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), $$"""
            { "format": 1, "id": "{{prefix}}-rules", "kind": "ruleset", "version": "1.0.0", "title": "Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "12" } ] },
              {
                "type": "character",
                "id": "hero",
                "name": "Aria",
                "race": "human",
                "stats": { "str": 12 },
                "vitals": { "tracks": { "hp": { "current": 12, "max": 12 } } },
                "progression": { "levels": [ { "class": "fighter", "gain": 12 } ] }
              },
              {
                "type": "character",
                "id": "reserve",
                "name": "Bram",
                "race": "human",
                "stats": { "str": 11 },
                "vitals": { "tracks": { "hp": { "current": 12, "max": 12 } } },
                "progression": { "levels": [ { "class": "fighter", "gain": 12 } ] }
              }
            ]
            """);

        return (rulesDir, artDir);
    }

    // -------------------------------------------------------------------------
    // #13299 — TS op set_portrait + character(id).portrait
    // -------------------------------------------------------------------------

    [Fact]
    public void SetPortrait_MutatesLivePortrait_UpdatesHudAndPersistsAcrossSaveLoad_AndRefusesInvalidAssets()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir) = WriteMinimalRulesAndArt(scratch, "port");

        string campDir = Path.Combine(scratch.Root, "port-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "port-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Port Camp",
              "requires": [
                { "id": "port-rules", "version": ">=1.0.0" },
                { "id": "port-art", "version": ">=1.0.0" }
              ],
              "scripts": {
                "files": [ "scripts/main.ts" ]
              },
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "campaign",
                "id": "camp",
                "name": "Port Camp",
                "start": { "area": "hall", "entry": "in" },
                "party": { "min": 1, "max": 4 },
                "starting_party": [ "port-rules:hero" ],
                "starting_roster": [ "port-rules:reserve" ]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [ "+--+", "|  |", "+--+" ],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              }
            ]
            """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "main.ts"), """
            command("swap-portrait", (words) => {
                op({ op: "set_portrait", member: words[1] ?? "", portrait: words[2] ?? "port-art:p1" });
            });
            command("clear-portrait", (words) => {
                op({ op: "set_portrait", member: words[1] ?? "", portrait: null });
            });
            command("bad-asset", (words) => {
                op({ op: "set_portrait", member: words[1] ?? "", portrait: "port-art:does_not_exist" });
            });
            command("bad-slot", (words) => {
                op({ op: "set_portrait", member: words[1] ?? "", portrait: "port-art:not_picture" });
            });
            command("bad-member", () => {
                op({ op: "set_portrait", member: "ghost.99", portrait: "port-art:p1" });
            });
            project("portrait_check", () => {
                const members = roster_members();
                return members.map(m => `${m.id}=${character(m.id).portrait ?? "null"}|r=${m.portrait ?? "null"}`).join(";");
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));

        // Verify generated tales.d.ts declares set_portrait and CharacterHandle.portrait.
        string dts = ScriptDeclarations.Generate(
            TalesDomains.Default,
            set.Rules!.Definitions.Select(d => (d.Type.Name, d.QualifiedId)),
            set.Root!);
        Assert.Contains("\"set_portrait\"", dts, StringComparison.Ordinal);
        Assert.Contains("portrait: string | null;", dts, StringComparison.Ordinal);

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11));
        runner.Begin(DeterministicRandom.Shared);

        string heroId = runner.State.Party[0].Id;
        string reserveId = runner.State.Roster[0].Id;
        Assert.Null(runner.State.Party[0].Portrait);

        // Set portrait on active party member & reserve roster member.
        List<PlayFact> setFacts = runner.Execute($"swap-portrait {heroId} port-art:p1", DeterministicRandom.Shared);
        Assert.Contains(setFacts.OfType<PortraitChangedFact>(), f => f.Character == heroId && f.Portrait == "port-art:p1");
        Assert.Equal("port-art:p1", runner.State.Party[0].Portrait?.QualifiedId);

        runner.Execute($"swap-portrait {reserveId} port-art:p2", DeterministicRandom.Shared);
        Assert.Equal("port-art:p2", runner.State.Roster[0].Portrait?.QualifiedId);

        // Check character(id).portrait and roster_members() projection.
        string diag = string.Join(" ", runner.Execute("view port-camp:portrait_check", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains($"{heroId}=port-art:p1|r=port-art:p1", diag, StringComparison.Ordinal);
        Assert.Contains($"{reserveId}=port-art:p2|r=port-art:p2", diag, StringComparison.Ordinal);

        // Swap live portrait to p2 and verify SessionProjection party HUD reflects the update immediately.
        string rulesPak = Path.Combine(scratch.Root, "port-rules.rpak");
        string artPak = Path.Combine(scratch.Root, "port-art.rpak");
        string campPak = Path.Combine(scratch.Root, "port-camp.rpak");
        Assert.Null(ContentPacker.Pack(rulesDir, rulesPak));
        Assert.Null(ContentPacker.Pack(artDir, artPak));
        Assert.Null(ContentPacker.Pack(campDir, campPak));
        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                GameSession session = new(new ModuleLibrary(_ =>
                [
                    ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                    ProductContentBundle.OpenContainer(engine.Content, artPak),
                    ProductContentBundle.OpenContainer(engine.Content, campPak),
                ]));
                session.Refresh();
                string bundle = Assert.Single(session.Campaigns).Bundle;
                GameCommands.Run(session, engine, JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "11" })).RootElement);
                string liveHeroId = session.Runner!.State.Party[0].Id;

                session.Execute(engine, $"swap-portrait {liveHeroId} port-art:p1");
                JsonObject beforeHud = SessionProjection.Build(session);
                Assert.Equal("port-art:p1", beforeHud["party"]![0]!["portrait"]!.GetValue<string>());

                session.Execute(engine, $"swap-portrait {liveHeroId} port-art:p2");
                JsonObject afterHud = SessionProjection.Build(session);
                Assert.Equal("port-art:p2", afterHud["party"]![0]!["portrait"]!.GetValue<string>());
            });
        }

        runner.Execute($"swap-portrait {heroId} port-art:p2", DeterministicRandom.Shared);

        // Refusals: unknown asset, non-picture slot, unknown member leave portrait untouched.
        List<PlayFact> badAsset = runner.Execute($"bad-asset {heroId}", DeterministicRandom.Shared);
        Assert.Contains(badAsset.OfType<ScriptFailedFact>(), f => f.Reason.Contains("set_portrait", StringComparison.Ordinal));
        Assert.Equal("port-art:p2", runner.State.Party[0].Portrait?.QualifiedId);

        List<PlayFact> badSlot = runner.Execute($"bad-slot {heroId}", DeterministicRandom.Shared);
        Assert.Contains(badSlot.OfType<ScriptFailedFact>(), f => f.Reason.Contains("set_portrait", StringComparison.Ordinal));
        Assert.Equal("port-art:p2", runner.State.Party[0].Portrait?.QualifiedId);

        List<PlayFact> badMember = runner.Execute("bad-member", DeterministicRandom.Shared);
        Assert.Contains(badMember.OfType<ScriptRefusedFact>(), f => f.Reason.Contains("set_portrait", StringComparison.Ordinal));

        // Save and reload round-trip preserves mutated portraits.
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "portrait_save.json", set, loadProblems);
        Assert.NotNull(reloaded);
        Assert.Empty(loadProblems);
        Assert.Equal("port-art:p2", reloaded!.Party[0].Portrait?.QualifiedId);
        Assert.Equal("port-art:p2", reloaded.Roster[0].Portrait?.QualifiedId);

        // Clearing portrait with null sets Portrait to null cleanly.
        List<PlayFact> cleared = runner.Execute($"clear-portrait {heroId}", DeterministicRandom.Shared);
        Assert.Contains(cleared.OfType<PortraitChangedFact>(), f => f.Character == heroId && f.Portrait is null);
        Assert.Null(runner.State.Party[0].Portrait);
        string afterClearDiag = string.Join(" ", runner.Execute("view port-camp:portrait_check", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains($"{heroId}=null|r=null", afterClearDiag, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // #13294 — ContinuousWorldDomain transport speed scaling + conditional surfaces
    // -------------------------------------------------------------------------

    [Fact]
    public void ContinuousWorld_TransportSpeedScaleAndConditionalSurfaces_WorkEndToEnd()
    {
        using TempModules scratch = new();
        WriteMinimalRulesAndArt(scratch, "ocean");
        string campDir = Path.Combine(scratch.Root, "ocean-test");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "ocean-test",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Ocean Test",
              "requires": [
                { "id": "ocean-rules", "version": ">=1.0.0" },
                { "id": "ocean-art", "version": ">=1.0.0" }
              ],
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "frozen", "value_type": "boolean", "initial": false },
              { "type": "variable", "id": "can_fly", "value_type": "boolean", "initial": false },
              { "type": "variable", "id": "flooded", "value_type": "boolean", "initial": false },
              { "type": "body", "id": "scout_body", "name": "Scout", "step_ms": 250, "move_speed": 4.0, "faction": "neutral" },
              {
                "type": "tactical_behavior",
                "id": "patrol_avoid",
                "name": "Patrol Avoid",
                "think_ms": 100,
                "start": "patrol",
                "states": {
                  "patrol": { "do": "patrol", "speed_scale": 1.0, "to": [] }
                }
              },
              { "type": "transport", "id": "horse", "name": "Horse", "speed": 2, "terrain": "land", "allow_indoor": true },
              { "type": "transport", "id": "ship", "name": "Ship", "speed": 1, "continuous_speed_scale": 2.5, "terrain": "land", "allow_indoor": true },
              { "type": "event", "id": "board_horse", "kind": "transport", "transport": "horse" },
              { "type": "event", "id": "board_ship", "kind": "transport", "transport": "ship" },
              { "type": "event", "id": "dismount_evt", "kind": "transport" },
              { "type": "event", "id": "entered_ice", "kind": "text", "text": "Your boots crunch on black ice!" },
              {
                "type": "campaign",
                "id": "ocean",
                "name": "Ocean Test",
                "start": { "area": "coast", "entry": "in" },
                "party": { "min": 1, "max": 1 },
                "starting_party": [ "ocean-rules:hero" ]
              },
              {
                "type": "area",
                "id": "coast",
                "name": "Coast",
                "renderer": "continuous",
                "clock": { "mode": "real_time" },
                "entries": { "in": { "at": [2, 5], "pos": [2.0, 5.0, 0.0], "facing": "east", "yaw": 90.0 } },
                "continuous": {
                  "bounds": { "min": [0, 0, -4], "max": [30, 20, 20] },
                  "walk_speed": 4.0,
                  "flight": { "when": "campaign.var.can_fly", "speed": 6.0, "ceiling": 12.0 },
                  "geometry": { "floor_z": 0.0 },
                  "surfaces": [
                    {
                      "id": "bridge",
                      "kind": "ground",
                      "min": [11, 8, -0.5],
                      "max": [26, 10, 0.5],
                      "speed_scale": 1.0
                    },
                    {
                      "id": "deep_ocean",
                      "kind": "fluid",
                      "min": [12, 0, -2],
                      "max": [26, 11.5, 0.5],
                      "passable_when": "campaign.transport == 'ocean-test:ship'",
                      "speed_scale": 0.3,
                      "speed_scale_when": [
                        { "when": "campaign.transport == 'ocean-test:ship'", "scale": 1.0 }
                      ],
                      "refusal": "Deep water blocks your path without a ship."
                    },
                    {
                      "id": "thin_trench",
                      "kind": "fluid",
                      "min": [10.0, 12.0, -2.0],
                      "max": [10.12, 14.0, 0.5],
                      "passable_when": "campaign.transport == 'ocean-test:ship'",
                      "refusal": "A deep trench blocks your path."
                    },
                    {
                      "id": "flood_channel",
                      "kind": "fluid",
                      "when": "campaign.var.flooded",
                      "min": [20, 12, -2],
                      "max": [24, 18, 0.5]
                    },
                    {
                      "id": "icy_patch",
                      "kind": "slippery",
                      "when": "campaign.var.frozen",
                      "min": [2, 12, -1],
                      "max": [8, 18, 1],
                      "speed_scale": 0.5,
                      "on_enter": "entered_ice"
                    }
                  ]
                }
              },
              {
                "type": "tactics",
                "id": "coast_tactics",
                "area": "coast",
                "bodies": [
                  {
                    "id": "scout",
                    "body": "scout_body",
                    "name": "Scout",
                    "pos": [18.5, 15.0, 0.0],
                    "behavior": "patrol_avoid",
                    "waypoints": [ [25.5, 15.0], [18.5, 15.0] ]
                  }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 13);
            CampaignRunner runner = new(rules, state)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };

            try
            {
                runner.Begin(DeterministicRandom.Shared);
                Definition coast = state.Area;
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);

                // 1. Measure foot displacement over 400ms on dry land.
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 2.0, 5.0, 0.0), Yaw: 90.0));
                runner.Execute("move forward 400ms", DeterministicRandom.Shared);
                double footDist = pose.X - 2.0;
                Assert.True(footDist > 0.5, $"Expected meaningful foot move, got {footDist:F2}");

                // 2. Board horse (speed: 2 -> default continuous_speed_scale = 2.0) -> significantly faster than foot.
                runner.RunEvent(rules.Find(DefinitionTypes.Event, "ocean-test:board_horse", out _)!, DeterministicRandom.Shared);
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 2.0, 5.0, 0.0), Yaw: 90.0));
                runner.Execute("move forward 400ms", DeterministicRandom.Shared);
                double horseDist = pose.X - 2.0;
                Assert.True(horseDist > footDist * 1.65, $"Expected horse (speed 2) to move much farther than foot: horse={horseDist:F2}, foot={footDist:F2}");

                // 3. Board ship (explicit continuous_speed_scale: 2.5) -> faster still than horse.
                runner.RunEvent(rules.Find(DefinitionTypes.Event, "ocean-test:board_ship", out _)!, DeterministicRandom.Shared);
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 2.0, 5.0, 0.0), Yaw: 90.0));
                runner.Execute("move forward 400ms", DeterministicRandom.Shared);
                double shipDist = pose.X - 2.0;
                Assert.True(shipDist > horseDist * 1.1, $"Expected ship (continuous_speed_scale 2.5) > horse (2.0): ship={shipDist:F2}, horse={horseDist:F2}");

                // 4. Dismount to foot and try walking east into deep_ocean (X >= 12): must be blocked with refusal while turning works.
                runner.RunEvent(rules.Find(DefinitionTypes.Event, "ocean-test:dismount_evt", out _)!, DeterministicRandom.Shared);
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 11.4, 5.0, 0.0), Yaw: 90.0));
                List<PlayFact> footBlocked = runner.Execute("move forward 600ms", DeterministicRandom.Shared);
                Assert.True(pose.X < 12.0, $"Foot should not enter deep_ocean; got X={pose.X:F2}");
                Assert.Contains(footBlocked.OfType<RefusedFact>(), r => r.Reason == "Deep water blocks your path without a ship.");

                // Turning along the shoreline still works even while pushing forward into the blocked surface.
                runner.Execute("hold forward", DeterministicRandom.Shared);
                runner.Execute("hold turn_right", DeterministicRandom.Shared);
                runner.Execute("wait 250ms", DeterministicRandom.Shared);
                runner.Execute("release", DeterministicRandom.Shared);
                Assert.True(pose.X < 12.0, $"Should remain on land while pushing & turning; got X={pose.X:F2}");
                Assert.True(pose.Yaw > 105.0, $"Expected yaw to keep turning while forward blocked; got Yaw={pose.Yaw:F1}");

                // 5. Horse is also blocked from deep_ocean.
                runner.RunEvent(rules.Find(DefinitionTypes.Event, "ocean-test:board_horse", out _)!, DeterministicRandom.Shared);
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 11.4, 5.0, 0.0), Yaw: 90.0));
                runner.Execute("move forward 600ms", DeterministicRandom.Shared);
                Assert.True(pose.X < 12.0, $"Horse should not enter deep_ocean; got X={pose.X:F2}");

                // 6. Ship passes smoothly into deep_ocean and glides at full speed (speed_scale_when = 1.0 * 2.5).
                runner.RunEvent(rules.Find(DefinitionTypes.Event, "ocean-test:board_ship", out _)!, DeterministicRandom.Shared);
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 11.4, 5.0, 0.0), Yaw: 90.0));
                runner.Execute("move forward 600ms", DeterministicRandom.Shared);
                Assert.True(pose.X > 14.0, $"Ship should sail cleanly across deep_ocean; got X={pose.X:F2}");
                Assert.Equal("deep_ocean", pose.SurfaceId);

                // Dismounting over impassable deep_ocean is refused.
                List<PlayFact> dismountWater = runner.RunEvent(rules.Find(DefinitionTypes.Event, "ocean-test:dismount_evt", out _)!, DeterministicRandom.Shared);
                Assert.Contains(dismountWater.OfType<RefusedFact>(), r => r.Reason.Contains("Deep water", StringComparison.Ordinal));
                Assert.NotNull(state.Transport);

                // 7. Flying clears deep_ocean overhead on foot, and ending flight over deep_ocean lands cleanly instead of freezing in midair (R13294-3)!
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 10.5, 5.0, 0.0), Yaw: 90.0));
                runner.RunEvent(rules.Find(DefinitionTypes.Event, "ocean-test:dismount_evt", out _)!, DeterministicRandom.Shared);
                Assert.Null(state.Transport);
                state.Variables["can_fly"] = RustyTales.Kernel.Expressions.Value.Of(true);
                runner.Execute("hold fly_up", DeterministicRandom.Shared);
                runner.Execute("wait 1s", DeterministicRandom.Shared);
                runner.Execute("release fly_up", DeterministicRandom.Shared);
                Assert.True(pose.Flying && pose.Z > 1.0, $"Expected party airborne above ocean slab, Z={pose.Z:F2}");
                runner.Execute("move forward 1.4s", DeterministicRandom.Shared);
                Assert.True(pose.X > 13.5, $"Flying should pass freely over deep_ocean; got X={pose.X:F2}");

                // End flight directly above deep_ocean -> gravity lands cleanly at Z~0 without midair freeze, and party can walk back to shore!
                state.Variables["can_fly"] = RustyTales.Kernel.Expressions.Value.Of(false);
                runner.Execute("wait 1.5s", DeterministicRandom.Shared);
                Assert.False(pose.Flying);
                Assert.True(pose.Grounded, $"Expected party grounded after ending flight over water, Z={pose.Z:F2}");
                Assert.True(pose.Z < 0.2, $"Expected party landed on floor after ending flight, Z={pose.Z:F2}");
                Assert.Equal("deep_ocean", pose.SurfaceId);

                // Walk west back onto dry shore (wading at speed_scale 0.3), then confirm ground re-entry from shore remains blocked.
                runner.Execute("turn west", DeterministicRandom.Shared);
                runner.Execute("move forward 4s", DeterministicRandom.Shared);
                Assert.True(pose.X < 12.0, $"Expected party to escape back to dry shore; got X={pose.X:F2}");
                runner.Execute("turn east", DeterministicRandom.Shared);
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 11.4, 5.0, 0.0), Yaw: 90.0));
                runner.Execute("move forward 600ms", DeterministicRandom.Shared);
                Assert.True(pose.X < 12.0, $"Ground re-entry from shore must remain blocked; got X={pose.X:F2}");

                // 7b. Ordered swept classification (R13294-2): higher-priority passable bridge over deep_ocean allows crossing,
                // stepping off bridge into water is blocked, and crossing a thin uncovered water trench is blocked!
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 11.4, 9.0, 0.0), Yaw: 90.0));
                runner.Execute("move forward 800ms", DeterministicRandom.Shared);
                Assert.True(pose.X > 13.0, $"Walking along passable bridge over deep_ocean must succeed; got X={pose.X:F2}");
                Assert.Equal("bridge", pose.SurfaceId);

                // Stepping north off the bridge (Y=9 -> Y<8) into deep_ocean must be blocked.
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 14.0, 8.2, 0.0), Yaw: 0.0));
                runner.Execute("move forward 500ms", DeterministicRandom.Shared);
                Assert.True(pose.Y >= 8.0, $"Stepping off bridge into deep_ocean must be blocked; got Y={pose.Y:F2}");

                // Crossing a thin uncovered water trench [10.0..10.12] in a single step must be blocked.
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 9.8, 13.0, 0.0), Yaw: 90.0));
                List<PlayFact> trenchBlocked = runner.Execute("move forward 500ms", DeterministicRandom.Shared);
                Assert.True(pose.X < 10.0, $"Crossing thin uncovered water trench must be blocked; got X={pose.X:F2}");
                Assert.Contains(trenchBlocked.OfType<RefusedFact>(), r => r.Reason == "A deep trench blocks your path.");

                // 7c. Tactical hazard avoidance honors conditional `when` guards (R13294-1):
                // While flooded == false, the patrolling scout crosses X=[20..24]; while flooded == true, it avoids entering.
                TacticsState tacticsState = TacticsDomain.StateOf(state.Domains);
                TacticalBody scout = tacticsState.Areas[coast.QualifiedId]["scout"];
                state.Variables["flooded"] = RustyTales.Kernel.Expressions.Value.Of(false);
                scout.SetWorldPose(19.2, 15.0, 0.0, 90.0);
                runner.Execute("wait 1s", DeterministicRandom.Shared);
                Assert.True(scout.WorldX > 20.5, $"Scout should patrol across dry conditional flood_channel; got X={scout.WorldX:F2}");

                state.Variables["flooded"] = RustyTales.Kernel.Expressions.Value.Of(true);
                scout.SetWorldPose(19.2, 15.0, 0.0, 90.0);
                runner.Execute("wait 1s", DeterministicRandom.Shared);
                Assert.True(scout.WorldX < 20.0, $"Scout with avoid_hazards must not enter active flood_channel; got X={scout.WorldX:F2}");

                // 8. Surface `when` guard: icy_patch is inactive while frozen==false, active when frozen==true.
                state.Variables["can_fly"] = RustyTales.Kernel.Expressions.Value.Of(false);
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 1.5, 15.0, 0.0), Yaw: 90.0));
                List<PlayFact> unfrozenFacts = runner.Execute("move forward 500ms", DeterministicRandom.Shared);
                Assert.NotEqual("icy_patch", pose.SurfaceId);
                Assert.DoesNotContain(unfrozenFacts.OfType<TextFact>(), t => t.Text.Contains("black ice", StringComparison.Ordinal));

                state.Variables["frozen"] = RustyTales.Kernel.Expressions.Value.Of(true);
                pose.Place(coast, new WorldPose(new WorldPoint(coast.QualifiedId, 1.5, 15.0, 0.0), Yaw: 90.0));
                List<PlayFact> frozenFacts = runner.Execute("move forward 500ms", DeterministicRandom.Shared);
                Assert.Equal("icy_patch", pose.SurfaceId);
                Assert.Contains(frozenFacts.OfType<TextFact>(), t => t.Text.Contains("black ice", StringComparison.Ordinal));
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void ContinuousAndTransportValidation_RejectsInvalidScaleValues()
    {
        using TempModules scratch = new();
        WriteMinimalRulesAndArt(scratch, "badsc");
        string campDir = Path.Combine(scratch.Root, "bad-scales");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "bad-scales",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Bad Scales",
              "requires": [
                { "id": "badsc-rules", "version": ">=1.0.0" },
                { "id": "badsc-art", "version": ">=1.0.0" }
              ],
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "transport", "id": "slow_boat", "name": "Slow Boat", "continuous_speed_scale": 0 },
              { "type": "campaign", "id": "c", "name": "C", "start": { "area": "a", "entry": "in" }, "party": { "min": 1, "max": 1 }, "starting_party": [ "badsc-rules:hero" ] },
              {
                "type": "area",
                "id": "a",
                "name": "A",
                "renderer": "continuous",
                "entries": { "in": { "at": [1, 1], "pos": [1, 1, 0], "facing": "north", "yaw": 0 } },
                "continuous": {
                  "geometry": { "floor_z": 0 },
                  "surfaces": [
                    {
                      "id": "mud",
                      "speed_scale": -0.5,
                      "speed_scale_when": [ { "when": "true", "scale": -1.0 } ]
                    }
                  ]
                }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "transport.continuous-speed-scale");
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.continuous" && d.JsonPath == "$[2].continuous.surfaces[0].speed_scale");
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.continuous" && d.JsonPath == "$[2].continuous.surfaces[0].speed_scale_when[0].scale");
    }

    // -------------------------------------------------------------------------
    // #13289 — combat.field.figure_scale + figure.combat_scale
    // -------------------------------------------------------------------------

    [Fact]
    public void CombatScene_FieldFigureScaleAndPerFigureCombatScale_ScaleCombatantsWithoutAffectingTerrainOrArea()
    {
        using TempModules scratch = new();
        string rulesDir = Path.Combine(scratch.Root, "sc-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "sc-rules", "kind": "ruleset", "version": "1.0.0", "title": "SC Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Adv", "experience": "class", "max_level": 5 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "amount": "1" } ]
              },
              {
                "type": "combat",
                "id": "scaled_fight",
                "name": "Scaled Fight",
                "presentation": "tactical",
                "surprise": "0",
                "initiative": "1",
                "initiative_by": "side",
                "initiative_order": "highest-first",
                "initiative_each": "round",
                "round_seconds": 6,
                "budget": [ { "id": "action", "per_turn": 1 } ],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "strike" } ],
                "field": {
                  "width": 6,
                  "height": 5,
                  "figure_scale": 0.3,
                  "terrain": {
                    "#": { "name": "Pillar", "passable": false, "blocks_sight": true }
                  }
                }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "human",
                "stats": { "str": 10 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [ { "class": "fighter", "gain": 20 } ] }
              },
              {
                "type": "character",
                "id": "squire",
                "name": "Squire",
                "race": "human",
                "stats": { "str": 10 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [ { "class": "fighter", "gain": 20 } ] }
              },
              {
                "type": "character",
                "id": "goblin",
                "name": "Goblin",
                "race": "human",
                "stats": { "str": 10 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [ { "class": "fighter", "gain": 20 } ] }
              },
              {
                "type": "character",
                "id": "boss",
                "name": "Boss",
                "race": "human",
                "stats": { "str": 10 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [ { "class": "fighter", "gain": 20 } ] }
              }
            ]
            """);

        string artDir = Path.Combine(scratch.Root, "sc-art");
        Directory.CreateDirectory(Path.Combine(artDir, "models"));
        File.Copy(SentinelGlb, Path.Combine(artDir, "models", "sentinel.glb"));
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "pillar.png"));
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "sc-art", "kind": "assets", "version": "1.0.0", "title": "SC Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              {
                "type": "asset",
                "id": "tall_model",
                "media": "model",
                "file": "models/sentinel.glb",
                "figure": { "kind": "rigged_glb", "height": 3.6 }
              },
              { "type": "asset", "id": "pillar_sheet", "media": "sheet", "file": "pillar.png", "frame_size": [32, 96], "faces": "right", "height": 1 }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "scale-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "scale-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Scale Camp",
              "requires": [
                { "id": "sc-rules", "version": ">=1.0.0" },
                { "id": "sc-art", "version": ">=1.0.0" }
              ],
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "figure", "id": "fig_class_fighter", "class": "sc-rules:fighter", "sprite": "sc-art:tall_model", "combat_scale": 0.5 },
              { "type": "figure", "id": "fig_hero", "character": "sc-rules:hero", "sprite": "sc-art:tall_model" },
              { "type": "figure", "id": "fig_goblin", "character": "sc-rules:goblin", "sprite": "sc-art:tall_model" },
              { "type": "figure", "id": "fig_boss", "character": "sc-rules:boss", "sprite": "sc-art:tall_model", "combat_scale": 0.5 },
              { "type": "figure", "id": "fig_pillar", "combat": "sc-rules:scaled_fight", "terrain": "#", "sprite": "sc-art:pillar_sheet" },
              {
                "type": "encounter",
                "id": "ambush",
                "name": "Ambush",
                "members": [
                  { "character": "sc-rules:goblin", "count": 1 },
                  { "character": "sc-rules:boss", "count": 1 }
                ],
                "terrain": [
                  "......",
                  "..#...",
                  "......",
                  "......",
                  "......"
                ]
              },
              { "type": "event", "id": "fight_evt", "kind": "combat", "combat": "sc-rules:scaled_fight", "encounter": "ambush" },
              {
                "type": "campaign",
                "id": "camp",
                "name": "Scale Camp",
                "start": { "area": "hall", "entry": "in" },
                "party": { "min": 1, "max": 4 },
                "starting_party": [ "sc-rules:hero", "sc-rules:squire" ]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [ "+--+--+", "|     |", "+--+--+" ],
                "cells": [ { "at": [1, 0], "prop": { "sprite": "sc-art:tall_model" }, "event": "fight_evt" } ],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition combatDef = rules.OfType(DefinitionTypes.Combat).Single();
        CombatField? parsedField = CombatField.Of(rules, combatDef);
        Assert.NotNull(parsedField);
        Assert.Equal(0.3f, parsedField!.FigureScale, 4);

        string rulesPak = Path.Combine(scratch.Root, "sc-rules.rpak");
        string artPak = Path.Combine(scratch.Root, "sc-art.rpak");
        string campPak = Path.Combine(scratch.Root, "scale-camp.rpak");
        Assert.Null(ContentPacker.Pack(rulesDir, rulesPak));
        Assert.Null(ContentPacker.Pack(artDir, artPak));
        Assert.Null(ContentPacker.Pack(campDir, campPak));

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(Rules.GameContentRoot, "vdtm.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ =>
            [
                ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                ProductContentBundle.OpenContainer(engine.Content, artPak),
                ProductContentBundle.OpenContainer(engine.Content, campPak),
            ]);
            GameSession session = new(library);
            session.Refresh();
            CampaignChoice choice = Assert.Single(session.Campaigns);
            GameCommands.Run(session, engine, JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "5" })).RootElement);

            using SceneView view = new(engine, library);
            // Measure full unscaled height of tall_model (height 3.6) as an AreaScene prop first.
            view.Show(session);
            float areaPropScaleY = view.PublishedAppearances
                .Select(f => f.Transform.Scale.Y)
                .First(sy => sy > 1.5f);

            // Enter tactical combat by stepping onto cell [1, 0] -> goblin scales by 1.35 * 0.3, boss scales by 1.35 * 0.3 * 0.5!
            session.Execute(engine, "east");
            Assert.Equal(Screen.Combat, session.Screen);
            view.Show(session);

            CombatObservation obs = session.Combat!;
            string heroId = obs.Combatants.Single(c => c.DefinitionId == "sc-rules:hero").Id;
            string squireId = obs.Combatants.Single(c => c.DefinitionId == "sc-rules:squire").Id;
            string goblinId = obs.Combatants.Single(c => c.DefinitionId == "sc-rules:goblin").Id;
            string bossId = obs.Combatants.Single(c => c.DefinitionId == "sc-rules:boss").Id;
            IFigure heroFig = view.ActiveCombatScene.FigureOf(heroId)!;
            IFigure squireFig = view.ActiveCombatScene.FigureOf(squireId)!;
            IFigure goblinFig = view.ActiveCombatScene.FigureOf(goblinId)!;
            IFigure bossFig = view.ActiveCombatScene.FigureOf(bossId)!;

            // Party hero has its own character figure omitting combat_scale -> must default to 1.0 (not inherit fighter class's 0.5, R13289-1).
            Assert.Equal(areaPropScaleY * 1.35f * 0.3f, heroFig.Placement.Scale.Y, 3);
            // Party squire falls back to fighter class figure (combat_scale: 0.5) -> must use 0.5.
            Assert.Equal(areaPropScaleY * 1.35f * 0.3f * 0.5f, squireFig.Placement.Scale.Y, 3);
            Assert.Equal(areaPropScaleY * 1.35f * 0.3f, goblinFig.Placement.Scale.Y, 3);
            Assert.Equal(areaPropScaleY * 1.35f * 0.3f * 0.5f, bossFig.Placement.Scale.Y, 3);

            // Terrain pillar figure must remain unaffected by combat.field.figure_scale (height ~ 1.0, not scaled to 0.3).
            AppearanceFact terrainFact = Assert.Single(view.PublishedAppearances, f => view.ActiveCombatScene.IsTerrainObject(f.ObjectId));
            Assert.True(terrainFact.Transform.Scale.Y >= 0.9f, $"Expected terrain figure unscaled (~1.0), got {terrainFact.Transform.Scale.Y:F3}");
        });
    }

    [Fact]
    public void CombatFigureScaleValidation_RejectsNonPositiveAndDisallowedSubjects()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir) = WriteMinimalRulesAndArt(scratch, "bfs");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "s.png"));
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "sheet", "media": "sheet", "file": "s.png", "frame_size": [32, 96] },
              { "type": "asset", "id": "icon", "media": "image", "file": "s.png" }
            ]
            """);
        File.WriteAllText(Path.Combine(rulesDir, "extra.json"), """
            [
              { "type": "item", "id": "sword", "name": "Sword", "kind": "weapon", "cost": 10, "currency": "gp", "weight": 2 },
              {
                "type": "combat",
                "id": "bad_c",
                "name": "Bad",
                "surprise": "0",
                "initiative": "1",
                "initiative_by": "side",
                "initiative_order": "highest-first",
                "initiative_each": "round",
                "round_seconds": 6,
                "budget": [ { "id": "action", "per_turn": 1 } ],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "never",
                "field": { "width": 4, "height": 4, "figure_scale": 0, "terrain": { "#": { "name": "Wall", "passable": false } } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "bad-fig-scale");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "bad-fig-scale",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Bad Fig Scale",
              "requires": [
                { "id": "bfs-rules", "version": ">=1.0.0" },
                { "id": "bfs-art", "version": ">=1.0.0" }
              ],
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "figure", "id": "f1", "character": "bfs-rules:hero", "sprite": "bfs-art:sheet", "combat_scale": -0.2 },
              { "type": "figure", "id": "f2", "item": "bfs-rules:sword", "icon": "bfs-art:icon", "combat_scale": 0.5 },
              { "type": "figure", "id": "f3", "combat": "bfs-rules:bad_c", "terrain": "#", "sprite": "bfs-art:sheet", "combat_scale": 0.5 },
              { "type": "campaign", "id": "c", "name": "C", "start": { "area": "a", "entry": "in" }, "party": { "min": 1, "max": 1 }, "starting_party": [ "bfs-rules:hero" ] },
              { "type": "area", "id": "a", "name": "A", "map": [ "+--+", "|  |", "+--+" ], "entries": { "in": { "at": [0, 0], "facing": "north" } } }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "combat.field" && d.JsonPath == "$[1].field.figure_scale");
        Assert.Contains(set.Diagnostics, d => d.Rule == "figure.combat-scale" && d.JsonPath == "$[0].combat_scale");
        Assert.Contains(set.Diagnostics, d => d.Rule == "figure.combat-scale" && d.JsonPath == "$[1].combat_scale");
        Assert.Contains(set.Diagnostics, d => d.Rule == "figure.combat-scale" && d.JsonPath == "$[2].combat_scale");
    }

    // -------------------------------------------------------------------------
    // #13300 — CombatScene (first_person) optional live area backdrop
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("stage")]
    [InlineData("area")]
    public void CombatScene_FirstPersonBackdrop_StageVsArea_WorksOverLiveVoxelArea(string backdropMode)
    {
        using TempModules scratch = new();
        string campDir = Path.Combine(scratch.Root, $"fp-{backdropMode}");
        Directory.CreateDirectory(campDir);
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(campDir, "foe.png"));
        File.WriteAllBytes(Path.Combine(campDir, "stone.png"), OneByOneRgbaPng);
        File.WriteAllText(Path.Combine(campDir, "module.json"), $$"""
            {
              "format": 1,
              "id": "fp-{{backdropMode}}",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "FP Backdrop",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "test-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "classic:human",
                "stats": { "str": 18, "dex": 14, "con": 14, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 40, "max": 40 } } },
                "progression": { "levels": [ { "class": "classic:fighter", "gain": 40 } ] },
                "belongings": { "equipment": [ "classic:long_sword" ] }
              },
              {
                "type": "character",
                "id": "slime",
                "name": "Slime",
                "race": "classic:human",
                "stats": { "str": 6, "dex": 6, "con": 6, "int": 6, "wis": 6, "cha": 6 },
                "vitals": { "tracks": { "hit_points": { "current": 1, "max": 1 } } },
                "progression": { "levels": [ { "class": "classic:fighter", "gain": 1 } ] }
              },
              { "type": "asset", "id": "foe_sheet", "media": "sheet", "file": "foe.png", "frame_size": [32, 96], "faces": "right", "height": 1 },
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              {
                "type": "surface_set",
                "id": "voxel_mats",
                "surfaces": {
                  "stone": { "texture": "stone_tex" },
                  "floor": { "texture": "stone_tex" }
                }
              },
              { "type": "figure", "id": "fig_slime", "character": "slime", "sprite": "foe_sheet" },
              {
                "type": "encounter",
                "id": "slime_pack",
                "name": "Slime Pack",
                "members": [ { "character": "slime", "count": 2 } ]
              },
              { "type": "event", "id": "ambush_evt", "kind": "combat", "combat": "classic:standard", "encounter": "slime_pack" },
              {
                "type": "campaign",
                "id": "camp",
                "name": "FP Camp",
                "combat_presentation": "first_person",
                "first_person_backdrop": "{{backdropMode}}",
                "start": { "area": "dungeon", "entry": "in" },
                "party": { "min": 1, "max": 4 },
                "starting_party": [ "hero" ]
              },
              {
                "type": "area",
                "id": "dungeon",
                "name": "Voxel Corridor",
                "renderer": "voxels",
                "voxels": {
                  "resolution": 8,
                  "surfaces": "voxel_mats",
                  "walls": "stone",
                  "floors": "floor",
                  "ceiling": 12
                },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "cells": [
                  { "at": [1, 1], "event": "ambush_evt" },
                  { "at": [1, 2], "event": "ambush_evt" }
                ],
                "entries": { "in": { "at": [1, 2], "facing": "north" } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, Rules.TestSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;

        List<string> containers = new[] { ClassicModuleDir, TestArtModuleDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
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
            CampaignChoice choice = Assert.Single(session.Campaigns);
            GameCommands.Run(session, engine, JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "9" })).RootElement);

            using SceneView view = new(engine, library);
            view.Show(session);
            IAreaRenderer? livePlayRenderer = view.ActiveAreaRenderer;
            Assert.NotNull(livePlayRenderer);
            Assert.IsType<VoxelAreaRenderer>(livePlayRenderer);

            // Step north onto [1, 1] (facing open north corridor [1, 0]) to enter first_person combat.
            session.Execute(engine, "north");
            Assert.Equal(Screen.Combat, session.Screen);
            view.Show(session);

            CombatObservation obs = session.Combat!;
            List<string> foeIds = obs.Combatants.Where(c => c.Side != 0).Select(c => c.Id).ToList();
            Assert.Equal(2, foeIds.Count);

            JsonObject projection = SessionProjection.Build(session);
            JsonObject fightJson = projection["fight"]!.AsObject();
            Assert.Equal("first_person", fightJson["presentation"]!.GetValue<string>());
            Assert.Equal(backdropMode, fightJson["firstPersonBackdrop"]!.GetValue<string>());

            if (backdropMode == "area")
            {
                Assert.True(view.ShowingCombat);
                Assert.True(view.ShowingArea);
                Assert.True(view.CombatUsesAreaBackdrop);
                Assert.True(view.ActiveCombatScene.UsesAreaBackdrop);
                // Live VoxelAreaRenderer must stay mounted (never left/destroyed during combat).
                Assert.Same(livePlayRenderer, view.ActiveAreaRenderer);
                // No boxed stage floor or backdrop wall objects may be emitted.
                Assert.DoesNotContain(view.PublishedAppearances, f => f.ObjectId == view.ActiveCombatScene.FloorObjectId);
                Assert.DoesNotContain(view.PublishedAppearances, f => f.ObjectId == view.ActiveCombatScene.BackdropObjectId);
                // Camera projection carries the live area camera pose and foes stand ahead of it (facing North = -Z).
                JsonArray camPos = fightJson["camera"]!["position"]!.AsArray();
                Vector3 cam = new((float)camPos[0]!.GetValue<double>(), (float)camPos[1]!.GetValue<double>(), (float)camPos[2]!.GetValue<double>());
                foreach (string foeId in foeIds)
                {
                    IFigure fig = view.ActiveCombatScene.FigureOf(foeId)!;
                    Assert.Contains(view.PublishedAppearances, f => fig.Objects.Contains(f.ObjectId));
                    Vector3 spot = view.ActiveCombatScene.StageSpots[foeId];
                    // Camera faces North (-Z), so enemy Z must be strictly less than camera Z.
                    Assert.True(spot.Z < cam.Z - 0.25f, $"Expected foe '{foeId}' ahead of North-facing camera: spot={spot}, cam={cam}");
                }

                // Ticking during combat keeps area renderer alive and clean.
                view.Advance(1, 1, 0.05, 0.05);
                view.Tick();
                Assert.Same(livePlayRenderer, view.ActiveAreaRenderer);

                // Resolve combat to victory and return to exploration: live voxel area stays mounted and combatant figures are removed.
                HashSet<ulong> foeObjectIds = foeIds
                    .SelectMany(id => view.ActiveCombatScene.FigureOf(id)!.Objects)
                    .ToHashSet();
                GameCommands.Run(session, engine, JsonDocument.Parse("""{ "action": "combat-mode", "mode": "auto" }""").RootElement);
                session.Continue();
                Assert.Equal(Screen.Play, session.Screen);
                view.Show(session);
                Assert.False(view.ShowingCombat);
                Assert.True(view.ShowingArea);
                Assert.Same(livePlayRenderer, view.ActiveAreaRenderer);
                Assert.Null(session.ActiveCombatAreaBackdrop);
                Assert.DoesNotContain(view.PublishedAppearances, f => foeObjectIds.Contains(f.ObjectId));

                // Turn south and step back onto [1, 2] facing the solid south wall immediately ahead (0.5 cells away):
                // ambush_evt fires again and enemies clamp strictly in front of the wall.
                session.Execute(engine, "around");
                session.Execute(engine, "forward");
                Assert.Equal(Screen.Combat, session.Screen);
                view.Show(session);
                CombatAreaBackdrop wallBackdrop = session.ActiveCombatAreaBackdrop!;
                Assert.True(wallBackdrop.FrontDistance < 0.5f, $"Expected enemies clamped in front of nearby wall (< 0.5), got {wallBackdrop.FrontDistance:F3}");
                Assert.True(wallBackdrop.Scale < 1.0f, $"Expected proportional scale < 1 when wall-clamped, got {wallBackdrop.Scale:F3}");

                // R13300-2: SessionProjection publishes camera.figureScale matching wallBackdrop.Scale.
                JsonObject wallProj = SessionProjection.Build(session);
                double projectedScale = wallProj["fight"]!["camera"]!["figureScale"]!.GetValue<double>();
                Assert.Equal(Math.Round(wallBackdrop.Scale, 4), projectedScale, 4);

                // R13300-1: At narrow 45-degree FOV against the same close wall with 4 foes, scale tracks the frustum
                // (below old 0.25 floor) so all four foes remain strictly inside the horizontal 16:9 viewport.
                session.FieldOfViewOverride = 45.0;
                view.Show(session);
                CombatAreaBackdrop narrowBackdrop = session.ActiveCombatAreaBackdrop!;
                Assert.True(narrowBackdrop.Scale < 0.20f, $"Expected scale to follow narrow 45° frustum (< 0.20), got {narrowBackdrop.Scale:F4}");

                CombatantObservation foeTemplate = obs.Combatants.First(c => c.Side != 0);
                CombatObservation fourFoesObs = obs with
                {
                    Combatants =
                    [
                        obs.Combatants.First(c => c.Side == 0),
                        foeTemplate with { Id = "f1", Name = "Slime 1" },
                        foeTemplate with { Id = "f2", Name = "Slime 2" },
                        foeTemplate with { Id = "f3", Name = "Slime 3" },
                        foeTemplate with { Id = "f4", Name = "Slime 4" },
                    ],
                };
                Dictionary<string, Vector3> fourSpots = CombatScene.WorldSpotsForAreaBackdrop(fourFoesObs, narrowBackdrop);
                double tanY45 = Math.Tan(45.0 * Math.PI / 360.0);
                double tanX45 = tanY45 * (16.0 / 9.0);
                float yawRad45 = (float)(narrowBackdrop.CameraYawDegrees * Math.PI / 180.0);
                Vector3 fwd45 = new(MathF.Sin(yawRad45), 0f, -MathF.Cos(yawRad45));
                Vector3 right45 = new(MathF.Cos(yawRad45), 0f, MathF.Sin(yawRad45));
                foreach ((string fid, Vector3 fspot) in fourSpots)
                {
                    Vector3 rel = fspot - narrowBackdrop.CameraPosition;
                    float vz = Vector3.Dot(rel, fwd45);
                    float vx = Vector3.Dot(rel, right45);
                    double u = 0.5 + (0.5 * (vx / (vz * tanX45)));
                    Assert.True(vz > 0.1f, $"Foe {fid} must be in front of camera, vz={vz:F3}");
                    Assert.InRange(u, 0.08, 0.92);
                }
            }
            else
            {
                Assert.True(view.ShowingCombat);
                Assert.False(view.ShowingArea);
                Assert.False(view.CombatUsesAreaBackdrop);
                Assert.False(view.ActiveCombatScene.UsesAreaBackdrop);
                Assert.Null(view.ActiveAreaRenderer);
                Assert.Contains(view.PublishedAppearances, f => f.ObjectId == view.ActiveCombatScene.FloorObjectId);
                Assert.Contains(view.PublishedAppearances, f => f.ObjectId == view.ActiveCombatScene.BackdropObjectId);
                Assert.Null(fightJson["camera"]!["position"]);
            }
        });
    }
}
