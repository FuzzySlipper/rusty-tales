using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

public sealed class TitleScreenAndContinuousFixesTests
{
    [Fact]
    public void InteractableSprites_VisibleWhileUncollected_SuppressedFromAutoCollectReticlePrompt_AndHiddenOnceCollected()
    {
        using TempModules scratch = new();
        string campDir = WriteContinuousDoorAndPickupFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 7, new EngineSpatialBackend(engine.Spatial));
            try
            {
                Definition area = runner.State.Area;

                // At full HP (100/100), medikit has when: "self.hp < 100" AND auto_collect: true,
                // so it MUST still be visually drawn on the floor as a 3D billboard!
                IReadOnlyList<WorldInteraction.InteractableSpriteVisual> visuals = WorldInteraction.VisibleInteractableSprites(runner, area);
                WorldInteraction.InteractableSpriteVisual medikit = Assert.Single(visuals, v => v.Id == "floor_medikit");
                Assert.Equal("cont-art:medikit_img", medikit.Asset.QualifiedId);
                Assert.InRange(medikit.Height, 0.59f, 0.61f); // height 0.5 * scale 1.2 = 0.6

                // auto_collect: true pickup defaults to prompt: false, so it does NOT hijack reticle focus!
                WorldInteraction.Evaluation eval = WorldInteraction.Evaluate(runner);
                Assert.DoesNotContain(eval.Candidates, c => c.Id == "floor_medikit");

                // Injure the party and step the clock -> auto-collects and disappears from VisibleInteractableSprites!
                runner.State.Party[0].Tracks["hp"].Current = 60m;
                runner.Execute("wait 100ms", DeterministicRandom.Shared);
                Assert.Equal(85m, runner.State.Party[0].Tracks["hp"].Current);
                Assert.DoesNotContain(WorldInteraction.VisibleInteractableSprites(runner, area), v => v.Id == "floor_medikit");
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void ContinuousVoxelsMapDoor_AutoDiscoveredByReticle_OpensDespiteOccludedChestBehindIt_AndClearsCollision()
    {
        using TempModules scratch = new();
        string campDir = WriteContinuousDoorAndPickupFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 13, new EngineSpatialBackend(engine.Spatial));
            try
            {
                // Party starts in cell (1,1) at [1.5, 1.5, 0] facing east (yaw 90) directly at closed map door on east edge of (1,1),
                // with a chest interactable directly behind that closed door at [2.6, 1.5, 0.6].
                WorldInteraction.Evaluation before = WorldInteraction.Evaluate(runner);
                Assert.NotNull(before.Focused);
                Assert.Equal("door", before.Focused!.Kind);
                Assert.Equal("vault_door", before.Focused.Id);
                Assert.True(before.Focused.InSight);
                Assert.True(before.Focused.InReach);

                // Chest behind the closed door is occluded and MUST NOT shadow the closed door!
                WorldTargetSummary? chestBefore = before.Candidates.FirstOrDefault(c => c.Id == "hidden_chest");
                Assert.NotNull(chestBefore);
                Assert.False(chestBefore!.InSight);

                // Pressing `use` opens the closed map door cleanly instead of refusing on the occluded chest!
                List<PlayFact> useFacts = runner.Execute("use", DeterministicRandom.Shared);
                Assert.DoesNotContain(useFacts, f => f is RefusedFact);
                Assert.Contains(useFacts, f => f is DoorFact { Opened: true });

                // Now the closed door is gone from collision: the player can walk straight east into cell (2,1),
                // AND the chest behind the doorway is now in sight and focused!
                WorldInteraction.Evaluation afterOpen = WorldInteraction.Evaluate(runner);
                Assert.NotNull(afterOpen.Focused);
                Assert.Equal("hidden_chest", afterOpen.Focused!.Id);
                Assert.True(afterOpen.Focused.InSight);

                runner.Execute("move forward 600ms", DeterministicRandom.Shared);
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
                Assert.True(pose.X > 2.05, $"Expected player to walk through opened map door past X=2.0, but X={pose.X:F2}");
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void WorldInteraction_SpentOnceInteractableDropsFocusForAdjacentDoor_AndCloseChestBehindDoorStaysOccluded()
    {
        using TempModules scratch = new();
        string campDir = WriteContinuousDoorAndPickupFixture(scratch, includeNearKeyAndTightChest: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 19, new EngineSpatialBackend(engine.Spatial));
            try
            {
                // Move right up against the closed east door (edge at X=2.0; door slab front near X=1.875).
                // `near_key` (once: true) is at [1.7, 1.5, 0.5] in front of the door;
                // `tight_behind_chest` (radius: 0.5) is at [2.42, 1.5, 0.5], only 0.42u past the door edge.
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
                pose.X = 1.65;
                pose.Y = 1.5;
                pose.Z = 0.0;
                pose.Yaw = 90.0;
                pose.Pitch = 0.0;

                // Before opening: tight_behind_chest (0.42u behind the door, radius 0.5) MUST be occluded
                // (not bypassed by radius pullback) while near_key is focused in front of the door.
                WorldInteraction.Evaluation eval1 = WorldInteraction.Evaluate(runner);
                WorldTargetSummary tightChest = Assert.Single(eval1.Candidates, c => c.Id == "tight_behind_chest");
                Assert.False(tightChest.InSight, "Chest 0.42u behind closed door must be blocked from LOS.");
                Assert.False(tightChest.Acquirable);
                Assert.NotNull(eval1.Focused);
                Assert.Equal("near_key", eval1.Focused!.Id);

                // Plain `use` collects `near_key` (once: true).
                List<PlayFact> keyFacts = runner.Execute("use", DeterministicRandom.Shared);
                Assert.Contains(keyFacts, f => f is WorldInteractionFact { TargetId: "near_key" });

                // Immediately afterward, spent `near_key` MUST NOT keep focus; the adjacent closed `vault_door` wins `*` focus!
                WorldInteraction.Evaluation eval2 = WorldInteraction.Evaluate(runner);
                WorldTargetSummary spentKey = Assert.Single(eval2.Candidates, c => c.Id == "near_key");
                Assert.True(spentKey.Opened);
                Assert.False(spentKey.Acquirable, "Spent once:true interactable must not stay acquirable.");
                Assert.NotNull(eval2.Focused);
                Assert.Equal("vault_door", eval2.Focused!.Id);

                // Plain `use` opens the closed map door cleanly instead of printing "has already been used".
                List<PlayFact> doorFacts = runner.Execute("use", DeterministicRandom.Shared);
                Assert.Contains(doorFacts, f => f is DoorFact { Opened: true });

                // Explicit `use near_key` still gives the spent message.
                List<PlayFact> explicitSpent = runner.Execute("use near_key", DeterministicRandom.Shared);
                Assert.Contains(explicitSpent, f => f is TextFact tf && tf.Text.Contains("has already been used", StringComparison.OrdinalIgnoreCase));

                // Now that the door is open, `tight_behind_chest` is in sight and acquires focus!
                WorldInteraction.Evaluation eval3 = WorldInteraction.Evaluate(runner);
                Assert.NotNull(eval3.Focused);
                Assert.Equal("tight_behind_chest", eval3.Focused!.Id);
                Assert.True(eval3.Focused.InSight);
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void SceneView_AreaLoadCover_HoldsUntilNextUpdateReadsResourcePreparationBatchAndLiftsWhenComplete()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = WriteTitleScreenFixture(scratch);
        string rulesPack = EngineContentTests.Pack(rulesDir, scratch);
        string artPack = EngineContentTests.Pack(artDir, scratch);
        string campPack = EngineContentTests.Pack(campDir, scratch);

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ =>
                [
                    ProductContentBundle.OpenContainer(engine.Content, rulesPack),
                    ProductContentBundle.OpenContainer(engine.Content, artPack),
                    ProductContentBundle.OpenContainer(engine.Content, campPack),
                ]);
            GameSession session = new(library);
            session.Refresh();
            using SceneView view = new(engine, library);
            string bundle = Assert.Single(session.Campaigns).Bundle;

            // Title screen has no scene preparation cover.
            view.Show(session);
            Assert.False(view.IsPreparingScene);
            Assert.False(view.SceneCoverReadout()["active"]!.GetValue<bool>());

            // Start campaign into Play -> Show publishes the area and raises the cover on update 1.
            view.Advance(simulationStep: 1, admittedSteps: 1, stepSeconds: 1.0 / 60.0, hostSeconds: 1.0 / 60.0);
            RunCommand(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "7" }));
            RunCommand(session, engine, JsonSerializer.Serialize(new { action = "campaign-new-game", partyMode = "skip" }));
            Assert.Equal(Screen.Play, session.Screen);

            view.Show(session);
            Assert.True(view.IsPreparingScene);
            JsonObject activeCover = view.SceneCoverReadout();
            Assert.True(activeCover["active"]!.GetValue<bool>());
            Assert.Equal("Spire Gate", activeCover["label"]!.GetValue<string>());

            // Same update: must NOT read LastBatch yet (voxels/heightfields stage at end of update).
            Assert.True(view.PollResourcePreparation());
            Assert.True(view.IsPreparingScene);

            // Next update: PollResourcePreparation reads LastBatch once; headless host completes immediately -> lifts cover!
            view.Advance(simulationStep: 2, admittedSteps: 1, stepSeconds: 1.0 / 60.0, hostSeconds: 1.0 / 60.0);
            Assert.False(view.PollResourcePreparation());
            Assert.False(view.IsPreparingScene);
            Assert.True(view.NeedsOverlayRepublish());
            JsonObject liftedCover = view.SceneCoverReadout();
            Assert.False(liftedCover["active"]!.GetValue<bool>());
            Assert.False(view.NeedsOverlayRepublish());
        });
    }

    [Fact]
    public void CampaignTitleScreen_EntersCampaignTitle_AppliesNewGameOptionsBeforeIntro_SupportsPartyChoice_AndTracksSaves()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = WriteTitleScreenFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        string rulesPack = EngineContentTests.Pack(rulesDir, scratch);
        string artPack = EngineContentTests.Pack(artDir, scratch);
        string campPack = EngineContentTests.Pack(campDir, scratch);

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ =>
                [
                    ProductContentBundle.OpenContainer(engine.Content, rulesPack),
                    ProductContentBundle.OpenContainer(engine.Content, artPack),
                    ProductContentBundle.OpenContainer(engine.Content, campPack),
                ]));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;

            // Opening a campaign with title_screen lands on Screen.CampaignTitle (not straight into Party/Play).
            RunCommand(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" }));
            Assert.Equal(Screen.CampaignTitle, session.Screen);

            JsonObject proj = SessionProjection.Build(session);
            Assert.Equal("campaigntitle", proj["screen"]!.GetValue<string>());
            Assert.True(proj["hasTitleScreen"]!.GetValue<bool>());
            JsonObject ts = proj["titleScreen"]!.AsObject();
            Assert.Equal("The Crimson Spire", ts["title"]!.GetValue<string>());
            Assert.Equal("choice", ts["partyMode"]!.GetValue<string>());
            Assert.Equal("left", ts["layout"]!.GetValue<string>());
            Assert.Equal(3, ts["newGame"]!["options"]!.AsArray().Count);

            // Start New Game with Default Party + overridden New Game options -> skips Party, applies options BEFORE campaign.intro!
            RunCommand(session, engine, """
                {
                  "action": "campaign-new-game",
                  "partyMode": "default",
                  "seed": "777",
                  "options": {
                    "difficulty": "nightmare",
                    "ironman": true,
                    "banner": "Iron Wolves"
                  }
                }
                """);
            Assert.Equal(Screen.Play, session.Screen);
            Assert.Equal(777UL, session.Seed);
            Assert.NotNull(session.Runner);
            Assert.Equal("nightmare", session.Runner!.State.Variables["difficulty"].Text);
            Assert.True(session.Runner.State.Variables["ironman"].Boolean);
            Assert.Equal("Iron Wolves", session.Runner.State.Variables["banner"].Text);
            // campaign.intro checked `campaign.var.difficulty == 'nightmare'` and set `intro_saw_nightmare = true`!
            Assert.True(session.Runner.State.Variables["intro_saw_nightmare"].Boolean);

            // Save records into SaveIndex and appears in CampaignTitle's campaign-filtered saves list.
            RunCommand(session, engine, """{ "action": "save", "slot": "spire-1" }""");
            RunCommand(session, engine, """{ "action": "campaign-title" }""");
            Assert.Equal(Screen.CampaignTitle, session.Screen);

            JsonObject tsAfterSave = SessionProjection.Build(session)["titleScreen"]!.AsObject();
            JsonArray saves = tsAfterSave["saves"]!.AsArray();
            Assert.Single(saves);
            Assert.Equal("spire-1", saves[0]!["slot"]!.GetValue<string>());

            // Start New Game with Custom Party -> enters Screen.Party with empty roster ready to roll!
            RunCommand(session, engine, """{ "action": "campaign-new-game", "partyMode": "custom" }""");
            Assert.Equal(Screen.Party, session.Screen);
            Assert.Empty(session.Party);

            // Back from Party returns to Screen.CampaignTitle!
            RunCommand(session, engine, """{ "action": "campaign-title" }""");
            Assert.Equal(Screen.CampaignTitle, session.Screen);
        });
    }

    /// <summary>A hosted game back at its title screen (#12067): a guest who joins there sees it, and the next party starts without the old one's claims.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHostedCampaignTitleReachesAFreshGuestAndANewGameDropsTheOldClaims(bool external)
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = WriteTitleScreenFixture(scratch);
        List<string> packs = new[] { rulesDir, artDir, campDir }.Select(dir => EngineContentTests.Pack(dir, scratch)).ToList();
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            ModuleLibrary Library() => new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(Library());
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            RunCommand(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42", skipTitle = true }));
            RunCommand(session, engine, """{ "action": "begin" }""");
            Assert.Equal(Screen.Play, session.Screen);

            Seat ann;
            if (external)
            {
                ann = session.ExternalSeatJoin(engine, "ann", [0], out string? refused)!;
                Assert.Null(refused);
            }
            else
            {
                session.Table = new PartyTable();
                session.Table.Join(PartyTable.HostMember, "host-key", "Hana");
                ann = session.Table.Join(2, "ann-key", "Ann");
                session.Table.Claim(ann.Member, 0);
            }

            Assert.Equal(ann.Member, session.Table!.OwnerOf(0));
            RunCommand(session, engine, """{ "action": "campaign-title" }""");
            Assert.Equal(Screen.CampaignTitle, session.Screen);
            Assert.Empty(ann.Characters);

            GameSession guest = new(Library());
            using (JsonDocument view = JsonDocument.Parse(GameView.Of(session).ToJsonString()))
            {
                guest.ShowView(engine, view.RootElement);
            }

            Assert.Empty(guest.Notes);
            JsonObject shown = SessionProjection.Build(guest);
            Assert.Equal("campaigntitle", shown["screen"]!.GetValue<string>());
            Assert.Equal("The Crimson Spire", shown["titleScreen"]!["title"]!.GetValue<string>());

            RunCommand(session, engine, """{ "action": "campaign-new-game", "partyMode": "default" }""");
            Assert.Equal(Screen.Play, session.Screen);
            Assert.Same(ann, session.Table.SeatOf(ann.Member));
            Assert.True(ann.Connected);
            Assert.Empty(ann.Characters);
            Assert.Equal(PartyTable.HostMember, session.Table.OwnerOf(0));
            Assert.DoesNotContain(ann, session.Table.Voters);
        });
    }

    [Fact]
    public void CampaignTitleScreen_ValidationRejectsInvalidPartyModeAndUnknownVariables()
    {
        using TempModules scratch = new();
        (string _, string _, string campDir) = WriteTitleScreenFixture(scratch, badConfig: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "campaign.title_screen" && d.Message.Contains("Unknown campaign variable", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "campaign.title_screen" && d.Message.Contains("hideable title screen menu item", StringComparison.Ordinal));
    }

    private static void RunCommand(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument doc = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, doc.RootElement);
    }

    private static CampaignRunner StartCampaign(ModuleSet set, ulong seed, ISpatialBackend spatial)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, party, seed))
        {
            SpatialBackend = spatial,
        };
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static string WriteModule(TempModules scratch, string id, string kind, string definitionsJson, IReadOnlyList<string>? requires = null)
    {
        string reqJson = requires is null
            ? ""
            : string.Join(", ", requires.Select(r => TempModules.Require(r, "^0.1.0")));
        string dir = scratch.Module(id, kind, "0.1.0", reqJson);
        scratch.Write(Path.Combine(id, "definitions.json"), definitionsJson);
        return dir;
    }

    private static string WriteContinuousDoorAndPickupFixture(TempModules scratch, bool includeNearKeyAndTightChest = false)
    {
        WriteModule(scratch, "cont-rules", "ruleset",
            """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "min": 0, "max": "100", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "100" }] }
            ]
            """);

        string artDir = WriteModule(scratch, "cont-art", "assets",
            """
            [
              { "type": "asset", "id": "medikit_img", "media": "image", "file": "medikit.png" },
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              { "type": "surface_set", "id": "stone", "surfaces": { "wall": { "texture": "stone_tex" }, "floor": { "texture": "stone_tex" }, "ceiling": { "texture": "stone_tex" }, "door": { "texture": "stone_tex" } } }
            ]
            """);
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "medikit.png"));
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "stone.png"));

        string extraInteractables = includeNearKeyAndTightChest
            ? """
                  {
                    "id": "near_key",
                    "name": "Iron Key",
                    "kind": "fixture",
                    "pos": [1.82, 1.5, 1.15],
                    "radius": 0.35,
                    "once": true,
                    "text": "Picked up the Iron Key."
                  },
                  {
                    "id": "tight_behind_chest",
                    "name": "Doorway Cache",
                    "kind": "chest",
                    "pos": [2.42, 1.5, 0.8],
                    "radius": 0.5,
                    "text": "Opened the doorway cache."
                  },
            """
            : "";

        string campDir = WriteModule(scratch, "cont-camp", "campaign",
            $$"""
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "cont-rules:standard",
                  "levels": [{ "class": "cont-rules:delver", "gain": 100 }],
                  "experience": 0,
                  "attributes": { "aim": 12 },
                  "tracks": { "hp": { "current": 100, "max": 100 } },
                  "balances": { "gold": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "vault",
                "name": "Vault",
                "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+",
                  "|     |     |",
                  "+  +  +  +  +",
                  "|     D     |",
                  "+--+--+--+--+"
                ],
                "doors": [
                  { "id": "vault_door", "at": [1, 1], "facing": "east", "locked": false }
                ],
                "voxels": {
                  "surfaces": "cont-art:stone",
                  "walls": "wall",
                  "floors": "floor",
                  "ceilings": "ceiling",
                  "doors": "door",
                  "resolution": 4,
                  "ceiling": 10,
                  "door_height": 8
                },
                "continuous": {
                  "walk_speed": 4.0,
                  "eye_height": 1.2,
                  "reticle": { "reach": 3.5, "cone_angle": 45, "elevation_tolerance": 55, "scan_radius": 10 }
                },
                "interactables": [
                  {
                    "id": "floor_medikit",
                    "name": "Floor Medikit",
                    "kind": "pickup",
                    "pos": [1.5, 1.5, 0.0],
                    "sprite": "cont-art:medikit_img",
                    "height": 0.5,
                    "scale": 1.2,
                    "auto_collect": true,
                    "collect_radius": 0.6,
                    "when": "self.hp < 100",
                    "operations": [{ "op": "heal", "track": "cont-rules:hp", "amount": "25" }]
                  },
                  {{extraInteractables}}
                  {
                    "id": "hidden_chest",
                    "name": "Vault Chest",
                    "kind": "chest",
                    "pos": [2.6, 1.5, 0.6],
                    "radius": 0.4,
                    "text": "Opened the vault chest."
                  }
                ],
                "entries": {
                  "start": { "at": [1, 1], "facing": "east", "pos": [1.5, 1.5, 0.0], "yaw": 90, "pitch": 0 }
                }
              },
              {
                "type": "campaign",
                "id": "cont_camp",
                "name": "Continuous Test",
                "start": { "area": "vault", "entry": "start" },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """,
            requires: ["cont-rules", "cont-art"]);

        return campDir;
    }

    private static (string RulesDir, string ArtDir, string CampDir) WriteTitleScreenFixture(TempModules scratch, bool badConfig = false)
    {
        string rulesDir = WriteModule(scratch, "ts-rules", "ruleset",
            """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "min": 0, "max": "20", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "sword", "name": "Iron Sword", "kind": "weapon", "cost": 10, "currency": "gold", "weight": 2 }
            ]
            """);

        string artDir = scratch.Module("ts-art", "assets");

        string badHide = badConfig ? "\"hide\": [\"nonexistent_button\"]," : "";
        string badVar = badConfig ? "no_such_var" : "difficulty";
        string campDir = WriteModule(scratch, "ts-camp", "campaign",
            $$"""
            [
              { "type": "variable", "id": "difficulty", "value_type": "text", "initial": "'normal'" },
              { "type": "variable", "id": "ironman", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "banner", "value_type": "text", "initial": "'Wanderers'" },
              { "type": "variable", "id": "intro_saw_nightmare", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Bram",
                  "creation": "ts-rules:std",
                  "levels": [{ "class": "ts-rules:fighter", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gold": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "intro_check",
                "kind": "set",
                "variable": "intro_saw_nightmare",
                "value": "campaign.var.difficulty == 'nightmare'"
              },
              {
                "type": "area",
                "id": "gate",
                "name": "Spire Gate",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "spire",
                "name": "The Crimson Spire",
                "start": { "area": "gate", "entry": "start" },
                "intro": "intro_check",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "title_screen": {
                  "title": "The Crimson Spire",
                  "subtitle": "An original adventure",
                  "tagline": "v1.0",
                  "credits": "Built for Rusty Tales.",
                  "layout": "left",
                  "party_mode": "choice",
                  {{badHide}}
                  "new_game": {
                    "title": "Begin Expedition",
                    "allow_seed": true,
                    "options": [
                      {
                        "id": "difficulty",
                        "label": "Difficulty",
                        "kind": "select",
                        "default": "normal",
                        "choices": [
                          { "value": "normal", "label": "Normal" },
                          { "value": "nightmare", "label": "Nightmare" }
                        ],
                        "variable": "{{badVar}}"
                      },
                      {
                        "id": "ironman",
                        "label": "Ironman Mode",
                        "kind": "toggle",
                        "default": false,
                        "variable": "ironman"
                      },
                      {
                        "id": "banner",
                        "label": "Company Name",
                        "kind": "text",
                        "default": "Wanderers",
                        "variable": "banner"
                      }
                    ]
                  }
                }
              }
            ]
            """,
            requires: ["ts-rules", "ts-art"]);

        return (rulesDir, artDir, campDir);
    }
}
