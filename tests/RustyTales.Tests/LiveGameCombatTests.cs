using RustyTales.Core.Domains;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;

namespace RustyTales.Tests;

/// <summary>Checks that the ordinary Game surface keeps a large live party addressable at a save boundary.</summary>
public sealed class LiveGameCombatTests
{
    [Fact]
    public void ChainedLiveFightResetsFactCursorAndKeepsTheNextFightCoreOwned()
    {
        using TempModules modules = new();
        string campaign = LiveCampaignCombatTests.CampaignFixture(modules);
        modules.Write("tale/campaign.json", """
            {
              "type": "campaign",
              "id": "tale",
              "name": "Live combat tale",
              "start": { "area": "hall", "entry": "in" },
              "party": { "min": 2, "max": 2 },
              "starting_party": ["m1", "m2"],
              "intro": "fight"
            }
            """);
        modules.Write("tale/starters.json", """
            [
              {
                "type": "character", "id": "m1", "name": "Member 1", "race": "classic:human",
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 }, "spells_1": { "current": 0 }, "spells_2": { "current": 0 }, "spells_3": { "current": 0 }, "spells_4": { "current": 0 }, "spells_5": { "current": 0 } } },
                "stats": { "str": 16, "dex": 12, "con": 14, "int": 10, "wis": 10, "cha": 10 },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 10 }], "experience": 0, "class_experience": { "classic:fighter": 0 } },
                "belongings": { "balances": { "gold": 0 }, "equipment": ["classic:long_sword"] }
              },
              {
                "type": "character", "id": "m2", "name": "Member 2", "race": "classic:human",
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 }, "spells_1": { "current": 0 }, "spells_2": { "current": 0 }, "spells_3": { "current": 0 }, "spells_4": { "current": 0 }, "spells_5": { "current": 0 } } },
                "stats": { "str": 16, "dex": 12, "con": 14, "int": 10, "wis": 10, "cha": 10 },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 10 }], "experience": 0, "class_experience": { "classic:fighter": 0 } },
                "belongings": { "balances": { "gold": 0 }, "equipment": ["classic:long_sword"] }
              }
            ]
            """);
        using TempModules scratch = new();
        string[] containers =
        [
            EngineContentTests.Pack(Rules.ClassicPath, scratch),
            EngineContentTests.Pack(Path.Combine(Rules.FixturesRoot, "test-art"), scratch),
            PackCampaign(campaign, modules, scratch),
        ];

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => containers
                .Select(path => ProductContentBundle.OpenContainer(engine.Content, path))
                .ToList()));
            session.Refresh();
            Run(session, engine, JsonSerializer.Serialize(new
            {
                action = "open",
                campaign = Assert.Single(session.Campaigns).Bundle,
                seed = "41",
            }));
            Assert.Equal(Screen.Combat, session.Screen);
            Assert.Equal("tale:fight", session.Runner!.State.PendingCombat!.Event!.QualifiedId);

            bool reachedSecond = false;
            for (int step = 0; session.Runner.State.PendingCombat is not null && step < 300; step++)
            {
                CombatObservation observation = Assert.IsType<CombatObservation>(session.Combat);
                CombatDecision decision = Assert.IsType<CombatDecision>(observation.PendingDecision);
                if (CombatDomain.StateOf(session.Runner.State.Domains).Sequence == 2)
                {
                    reachedSecond = true;
                    Assert.Equal("tale:fight2", session.Runner.State.PendingCombat.Event.QualifiedId);
                    Assert.All(observation.Facts, fact => Assert.Contains(fact.Describe(), session.Log));
                    break;
                }

                if (decision.Kind is CombatDecisionKind.Interrupt or CombatDecisionKind.PostRoll)
                {
                    Run(session, engine, JsonSerializer.Serialize(new
                    {
                        action = "combat-decide",
                        decision = decision.Id,
                    }));
                    continue;
                }

                if (decision.Kind == CombatDecisionKind.Initiative)
                {
                    Run(session, engine, JsonSerializer.Serialize(new
                    {
                        action = "combat-decide",
                        decision = decision.Id,
                        option = decision.Options?.FirstOrDefault()?.Id,
                    }));
                    continue;
                }

                if (decision.Kind == CombatDecisionKind.Action)
                {
                    CombatantObservation actor = observation.Combatants.Single(member => member.Id == decision.ActorId);
                    CombatActionChoice? action = decision.Actions.FirstOrDefault(choice =>
                        choice.Targets.Any(target => target.Side != actor.Side && !target.Defeated));
                    if (action is CombatActionChoice attack)
                    {
                        CombatTargetChoice target = attack.Targets.First(candidate => candidate.Side != actor.Side && !candidate.Defeated);
                        CombatMoveChoice? move = attack.Moves.FirstOrDefault();
                        Run(session, engine, JsonSerializer.Serialize(new
                        {
                            action = "combat-action",
                            actor = decision.ActorId,
                            choice = attack.Id,
                            targets = new[] { target.Id },
                            path = move?.Path.Select(cell => new { x = cell.X, y = cell.Y }),
                        }));
                        continue;
                    }
                }

                Run(session, engine, JsonSerializer.Serialize(new
                {
                    action = "combat-end-turn",
                    actor = decision.ActorId,
                }));
            }

            Assert.True(reachedSecond, "The first live fight did not chain into its authored second fight.");
        });
    }

    [Fact]
    public void GamePayloadAndCliScriptKeepTheSamePackagedCombatContinuation()
    {
        using TempModules scratch = new();
        string campaign = Path.Combine(Rules.FixturesRoot, "test-tactical");
        string moduleLibrary = Path.Combine(Rules.RepositoryRoot, "modules");
        ModuleSet taSet = ModuleLoader.Load(Path.Combine(moduleLibrary, "three-action"), [moduleLibrary]);
        Assert.Empty(taSet.Diagnostics);
        RuleSet taRules = taSet.Rules!;
        Definition longsword = taRules.Find(DefinitionTypes.Item, "three-action:longsword", out _)!;
        Definition shortbow = taRules.Find(DefinitionTypes.Item, "three-action:shortbow", out _)!;
        List<ModuleDiagnostic> charProblems = [];
        using (ITalesRandomStream adaStream = DeterministicRandom.Shared.CreateScoped(31, "ada"))
        {
            Character ada = CharacterMaker.Build(taRules, Character.StampsOf(taSet), new CharacterBuildSpec(
                "Ada", Race: "three-action:human", Classes: ["three-action:fighter"],
                Attributes: new Dictionary<string, decimal> { ["str"] = 18, ["dex"] = 14, ["con"] = 14, ["int"] = 10, ["wis"] = 12, ["cha"] = 10 },
                Features: ["three-action:versatile_human", "three-action:warrior", "three-action:vicious_swing"]),
                new DiceRoller(DeterministicRandom.Shared, adaStream), charProblems)!;
            Assert.Empty(charProblems);
            ada.Equipment.Add(longsword);
            File.WriteAllText(Path.Combine(scratch.Root, "ada.json"), CharacterFile.ToJson(ada));
        }
        using (ITalesRandomStream bromStream = DeterministicRandom.Shared.CreateScoped(31, "brom"))
        {
            Character brom = CharacterMaker.Build(taRules, Character.StampsOf(taSet), new CharacterBuildSpec(
                "Brom", Race: "three-action:human", Classes: ["three-action:rogue"],
                Attributes: new Dictionary<string, decimal> { ["str"] = 12, ["dex"] = 18, ["con"] = 14, ["int"] = 10, ["wis"] = 14, ["cha"] = 10 },
                Features: ["three-action:versatile_human", "three-action:criminal", "three-action:thief", "three-action:nimble_dodge"]),
                new DiceRoller(DeterministicRandom.Shared, bromStream), charProblems)!;
            Assert.Empty(charProblems);
            brom.Equipment.Add(shortbow);
            File.WriteAllText(Path.Combine(scratch.Root, "brom.json"), CharacterFile.ToJson(brom));
        }
        string beforePath = Path.Combine(scratch.Root, "bridge-before.json");
        string setupScript = Path.Combine(scratch.Root, "bridge-setup.script");
        File.WriteAllText(setupScript, "choose 2\nforward\n");

        (int setupCode, string setupOutput) = CampaignTests.Run(scratch,
            "play", "--campaign", campaign, "--modules", moduleLibrary,
            "--party", "ada.json,brom.json", "--seed", "31", "--combat-control", "manual",
            "--script", setupScript, "--save", "bridge-before.json", "--json");
        Assert.Equal(0, setupCode);
        Assert.True(File.Exists(beforePath), setupOutput);

        string[] moduleIds = ["three-action", "test-art", "test-tactical-ext", "test-tactical"];
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            PersistenceRoot = Path.Combine(scratch.Root, "persistence"),
        });

        (string Payload, CombatCommand.UseAction Command) bridge = host.Call(engine =>
        {
            List<string> containers = moduleIds
                .Select(id => EngineContentTests.Pack(Rules.TestModulePath(id), scratch))
                .ToList();
            using SaveSlots slots = new(new EngineStateStore(engine, SaveSlots.Scope));
            slots.Write("bridge-before", File.ReadAllText(beforePath));
            GameSession session = new(new ModuleLibrary(_ => containers
                .Select(path => ProductContentBundle.OpenContainer(engine.Content, path))
                .ToList()));
            session.Refresh();
            Run(session, engine, "{ \"action\": \"load\", \"slot\": \"bridge-before\" }");
            Assert.Equal(Screen.Combat, session.Screen);

            CombatObservation observation = Assert.IsType<CombatObservation>(session.Combat);
            CombatDecision decision = Assert.IsType<CombatDecision>(observation.PendingDecision);
            CombatActionChoice action = decision.Actions.First(choice => choice.Targets.Count > 0);
            CombatTargetChoice target = action.Targets.First(candidate => !candidate.Defeated);
            CombatMoveChoice? move = action.Moves.FirstOrDefault();
            CombatCommand.UseAction command = new(
                decision.ActorId,
                action.Id,
                [target.Id],
                move?.Path);
            JsonObject payload = new()
            {
                ["action"] = "combat-action",
                ["actor"] = decision.ActorId,
                ["choice"] = action.Id,
                ["targets"] = new JsonArray(target.Id),
            };
            if (move is not null)
            {
                payload["path"] = new JsonArray(move.Path
                    .Select(cell => (JsonNode)new JsonObject { ["x"] = cell.X, ["y"] = cell.Y })
                    .ToArray());
            }

            return (payload.ToJsonString(), command);
        });

        string actionScript = Path.Combine(scratch.Root, "bridge-action.script");
        string cliAction = $"combat action {CliWord(bridge.Command.ActorId)} {CliWord(bridge.Command.ActionId)}"
            + string.Concat(bridge.Command.TargetIds.Select(target => $" --target {CliWord(target)}"));
        if (bridge.Command.Path is { Count: > 0 } path)
        {
            cliAction += $" --path {string.Join(';', path.Select(cell => $"{cell.X},{cell.Y}"))}";
        }

        File.WriteAllText(actionScript, cliAction + Environment.NewLine + $"combat end-turn {CliWord(bridge.Command.ActorId)}" + Environment.NewLine);
        string afterPath = Path.Combine(scratch.Root, "bridge-after.json");
        (int actionCode, string actionOutput) = CampaignTests.Run(scratch,
            "play", "--campaign", campaign, "--modules", moduleLibrary,
            "--load", "bridge-before.json", "--script", actionScript,
            "--save", "bridge-after.json", "--json");
        Assert.Equal(0, actionCode);
        Assert.True(File.Exists(afterPath), actionOutput);

        host.Call(engine =>
        {
            List<string> containers = moduleIds
                .Select(id => EngineContentTests.Pack(Rules.TestModulePath(id), scratch))
                .ToList();
            using SaveSlots slots = new(new EngineStateStore(engine, SaveSlots.Scope));
            slots.Write("bridge-before", File.ReadAllText(beforePath));
            GameSession session = new(new ModuleLibrary(_ => containers
                .Select(path => ProductContentBundle.OpenContainer(engine.Content, path))
                .ToList()));
            session.Refresh();
            Run(session, engine, "{ \"action\": \"load\", \"slot\": \"bridge-before\" }");
            Run(session, engine, bridge.Payload);
            long planned = session.Runner!.State.Time.GameMs;
            Run(session, engine, JsonSerializer.Serialize(new { action = "combat-end-turn", actor = bridge.Command.ActorId }));
            Assert.True(session.Runner.State.Time.GameMs > planned);

            Assert.Empty(session.Notes);
            Assert.Equal(File.ReadAllText(afterPath), KeptContent.WithoutIdentities(SaveFile.ToJson(session.Runner!.State, session.Set!)));
            Assert.NotNull(session.Combat);
            using JsonDocument cli = JsonDocument.Parse(actionOutput);
            Assert.Contains(cli.RootElement.GetProperty("transcript").EnumerateArray(), step =>
                step.TryGetProperty("command", out JsonElement command)
                && command.GetString() == cliAction);
        });
    }

    [Fact]
    public void LargePartyLiveProjectionKeepsStableMemberIdsAndControllerOverrideAcrossSave()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            PersistenceRoot = Path.Combine(scratch.Root, "persistence"),
        });
        host.Call(engine =>
        {
            string tacticalCopy = Path.Combine(scratch.Root, "tactical-12");
            CampaignTests.Copy(Rules.TestModulePath("test-tactical"), tacticalCopy);
            string[] ids = Enumerable.Range(1, 12).Select(i => $"m{i}").ToArray();
            string membersJson = string.Join(",\n", Enumerable.Range(1, 12).Select(i => $$"""
                {
                  "type": "character", "id": "m{{i}}", "name": "Member {{i}}", "race": "three-action:human",
                  "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 }, "dying": { "current": 0 }, "wounded": { "current": 0 }, "font": { "current": 0 }, "spells_1": { "current": 0 }, "spells_2": { "current": 0 }, "spells_3": { "current": 0 }, "shield_points": { "current": 0 } } },
                  "stats": { "str": 18, "dex": 14, "con": 14, "int": 10, "wis": 12, "cha": 10 },
                  "progression": { "levels": [{ "class": "three-action:fighter", "gain": 18, "features": ["three-action:vicious_swing"] }], "milestone_features": ["three-action:versatile_human", "three-action:warrior"], "experience": 0 },
                  "belongings": { "balances": { "gold": 0 }, "equipment": ["three-action:longsword"] }
                }
                """));
            File.WriteAllText(Path.Combine(tacticalCopy, "characters", "twelve.json"), $"[\n{membersJson}\n]");
            string campPath = Path.Combine(tacticalCopy, "campaign.json");
            JsonObject campObj = JsonNode.Parse(File.ReadAllText(campPath))!.AsObject();
            campObj["starting_party"] = new JsonArray(ids.Select(id => (JsonNode)id).ToArray());
            File.WriteAllText(campPath, campObj.ToJsonString());

            string tacticalPack = Path.Combine(scratch.Root, "tactical-12.rpak");
            (int packCode, string packOut) = CampaignTests.Run(scratch, "module", "pack", tacticalCopy,
                "--modules", Rules.FixturesRoot, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--output", tacticalPack);
            Assert.True(packCode == 0, packOut);
            List<string> containers = new[] { "three-action", "test-art", "test-tactical-ext" }
                .Select(id => EngineContentTests.Pack(Rules.TestModulePath(id), scratch))
                .Append(tacticalPack)
                .ToList();
            GameSession session = new(new ModuleLibrary(_ => containers
                .Select(path => ProductContentBundle.OpenContainer(engine.Content, path))
                .ToList()));
            session.Refresh();
            Run(session, engine, JsonSerializer.Serialize(new
            {
                action = "open",
                campaign = Assert.Single(session.Campaigns).Bundle,
                seed = "31",
            }));

            Assert.Equal(12, session.Runner!.State.Party.Count);
            Run(session, engine, """{ "action": "play", "command": "choose 2" }""");
            Run(session, engine, """{ "action": "play", "command": "forward" }""");
            Assert.Equal(Screen.Combat, session.Screen);

            JsonObject Fight() => SessionProjection.Build(session)["fight"]!.AsObject();
            JsonObject initial = Fight();
            JsonArray members = initial["members"]!.AsArray();
            List<JsonNode?> party = members.Where(member => member!["side"]!.GetValue<int>() == 0).ToList();
            Assert.Equal(12, party.Count);
            Assert.Equal(members.Count, members.Select(member => member!["id"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count());
            Assert.All(members, member => Assert.NotNull(member!["value"]));
            JsonObject member12 = party.Single(member => member!["name"]!.GetValue<string>() == "Member 12")!.AsObject();
            Assert.Equal("Member 12", member12["name"]!.GetValue<string>());
            Assert.Equal("manual", member12["controller"]!.GetValue<string>());

            JsonObject decision = initial["decision"]!.AsObject();
            string activeActor = decision["actorId"]!.GetValue<string>();
            string overrideActor = activeActor == member12["id"]!.GetValue<string>()
                ? party.Single(member => member!["name"]!.GetValue<string>() == "Member 11")!["id"]!.GetValue<string>()
                : member12["id"]!.GetValue<string>();
            Run(session, engine, JsonSerializer.Serialize(new
            {
                action = "combat-control",
                actor = overrideActor,
                mode = "auto",
            }));
            Assert.Equal("automatic", Fight()["members"]!.AsArray()
                .Single(member => member!["id"]!.GetValue<string>() == overrideActor)!["controller"]!.GetValue<string>());

            Run(session, engine, """{ "action": "save", "slot": "large-live" }""");
            Run(session, engine, """{ "action": "load", "slot": "large-live" }""");
            Assert.Equal(Screen.Combat, session.Screen);
            JsonObject restored = Fight();
            Assert.Equal("automatic", restored["members"]!.AsArray()
                .Single(member => member!["id"]!.GetValue<string>() == overrideActor)!["controller"]!.GetValue<string>());
        });
    }

    [Fact]
    public void FreeTacticalMovementAndCombatProjectionExposeGridWorldSpotsAndFeedbackEvents()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            string[] moduleIds = ["three-action", "test-art", "test-tactical-ext", "test-tactical"];
            List<string> containers = moduleIds
                .Select(id => EngineContentTests.Pack(Rules.TestModulePath(id), scratch))
                .ToList();
            GameSession session = new(new ModuleLibrary(_ => containers
                .Select(path => ProductContentBundle.OpenContainer(engine.Content, path))
                .ToList()));
            session.Refresh();
            Run(session, engine, JsonSerializer.Serialize(new
            {
                action = "open",
                campaign = Assert.Single(session.Campaigns).Bundle,
                seed = "42",
            }));
            Run(session, engine, """{ "action": "play", "command": "choose 2" }""");
            Run(session, engine, """{ "action": "play", "command": "forward" }""");
            Assert.Equal(Screen.Combat, session.Screen);

            JsonObject fight = SessionProjection.Build(session)["fight"]!.AsObject();
            Assert.Equal("tactical", fight["presentation"]!.GetValue<string>());
            Assert.Equal(12, fight["field"]!["width"]!.GetValue<int>());
            Assert.Equal(8, fight["field"]!["depth"]!.GetValue<int>());
            Assert.NotEmpty(fight["field"]!["terrain"]!.AsArray());
            Assert.True(fight["camera"]!["orthographic"]!.GetValue<bool>());
            Assert.All(fight["members"]!.AsArray(), m => Assert.NotNull(m!["worldPos"]));

            JsonObject decision = fight["decision"]!.AsObject();
            string actorId = decision["actorId"]!.GetValue<string>();
            JsonObject stride = decision["actions"]!.AsArray()
                .Select(node => node!.AsObject())
                .Single(choice => choice["isMove"]!.GetValue<bool>());
            JsonArray freeMoves = stride["freeMoves"]!.AsArray();
            Assert.True(freeMoves.Count >= 10, $"Expected many reachable tactical grid squares, got {freeMoves.Count}");
            // Longsword should appear in unavailableActions when starting across the gallery from enemies.
            Assert.NotNull(decision["unavailableActions"]);
            Assert.Contains(decision["unavailableActions"]!.AsArray(), node => node!["name"]!.GetValue<string>().Contains("Longsword", StringComparison.OrdinalIgnoreCase));

            // Pick a free destination cell not adjacent to any enemy and move directly there via GameCommands!
            JsonObject moveOption = freeMoves.Last()!.AsObject();
            int destX = moveOption["destination"]!["x"]!.GetValue<int>();
            int destY = moveOption["destination"]!["y"]!.GetValue<int>();
            Run(session, engine, JsonSerializer.Serialize(new
            {
                action = "combat-action",
                actor = actorId,
                choice = stride["id"]!.GetValue<string>(),
                targets = Array.Empty<string>(),
                path = moveOption["path"],
            }));

            JsonObject afterMove = SessionProjection.Build(session)["fight"]!.AsObject();
            JsonObject movedActor = afterMove["members"]!.AsArray()
                .Select(node => node!.AsObject())
                .Single(m => m["id"]!.GetValue<string>() == actorId);
            Assert.Equal(destX, movedActor["position"]!["x"]!.GetValue<int>());
            Assert.Equal(destY, movedActor["position"]!["y"]!.GetValue<int>());
        });
    }

    private static void Run(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument document = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, document.RootElement);
    }

    private static string CliWord(string value)
    {
        return value.Any(char.IsWhiteSpace) ? $"'{value}'" : value;
    }

    private static string PackCampaign(string campaign, TempModules modules, TempModules scratch)
    {
        string output = Path.Combine(scratch.Root, "tale.rpak");
        (int code, string printed) = CampaignTests.Run(scratch,
            "module", "pack", campaign,
            "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot,
            "--modules", modules.Root,
            "--output", output);
        Assert.Equal(0, code);
        return output;
    }
}
