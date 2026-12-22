using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Game;

namespace RustyTales.Tests;

/// <summary>Live-debug console shortcuts in <see cref="TalesDebugModule"/>.</summary>
public sealed class DebugConsoleTests
{
    [Fact]
    public void StartTeleportPlayEventHealAndQuitWorkThroughTheDebugModule()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            int publishes = 0;
            TalesDebugModule debug = new(session, engine, () => publishes++);

            Assert.True(debug.Help().Succeeded);
            DebugCommandResult campaigns = debug.Campaigns();
            Assert.True(campaigns.Succeeded);
            Assert.Contains("sample-crypt", campaigns.Message, StringComparison.Ordinal);

            // Quickstart Sample Crypt from title straight into play.
            DebugCommandResult started = debug.Start("sample-crypt", "3");
            Assert.True(started.Succeeded, started.Message);
            Assert.Equal(Screen.Play, session.Screen);
            Assert.Equal(1, publishes);

            // Inspect JSON state.
            DebugCommandResult stateResult = debug.State();
            Assert.True(stateResult.Succeeded);
            using (JsonDocument doc = JsonDocument.Parse(stateResult.Message))
            {
                Assert.Equal("play", doc.RootElement.GetProperty("screen").GetString());
                Assert.Equal(0, doc.RootElement.GetProperty("position").GetProperty("x").GetInt32());
                Assert.Equal(2, doc.RootElement.GetProperty("position").GetProperty("y").GetInt32());
            }

            // Teleport directly to [3, 0] facing south without walking.
            DebugCommandResult moved = debug.TeleportLocal(3, 0, "south");
            Assert.True(moved.Succeeded, moved.Message);
            Assert.Equal(3, session.Runner!.State.X);
            Assert.Equal(0, session.Runner.State.Y);
            Assert.Equal(Facing.South, session.Runner.State.Facing);

            // Execute an ordinary play command and verify quiet step doesn't pollute prose log with media tags.
            DebugCommandResult played = debug.Play("left");
            Assert.True(played.Succeeded, played.Message);
            Assert.Equal(Facing.East, session.Runner.State.Facing);
            Assert.DoesNotContain(session.Log, line => line.StartsWith("[music ", StringComparison.Ordinal) || line.StartsWith("[sound ", StringComparison.Ordinal));

            // Trigger an authored combat event directly.
            DebugCommandResult fight = debug.Event("guards");
            Assert.True(fight.Succeeded, fight.Message);
            Assert.Equal(Screen.Combat, session.Screen);

            // Heal restores party tracks.
            session.Runner.State.Party[0].Tracks["hit_points"].Current = 1;
            Assert.True(debug.Heal().Succeeded);
            Assert.True(session.Runner.State.Party[0].Tracks["hit_points"].Current > 1);

            // Quit returns to title.
            Assert.True(debug.Quit().Succeeded);
            Assert.Equal(Screen.Title, session.Screen);
        });
    }

    [Fact]
    public void WorkbenchBridgeCommandsAndProjectionExposeLiveStateAndJumps()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });

            // Default workbench URL and update via debug console & command payload.
            Assert.Contains("http://127.0.0.1:", debug.Workbench().Message, StringComparison.Ordinal);
            Assert.True(debug.Workbench("http://127.0.0.1:4199/").Succeeded);
            Assert.Equal("http://127.0.0.1:4199", session.WorkbenchUrl);

            using (JsonDocument urlCmd = JsonDocument.Parse("""{"action":"workbench-url","url":"http://127.0.0.1:4188/"}"""))
            {
                GameCommands.Run(session, engine, urlCmd.RootElement);
            }
            Assert.Equal("http://127.0.0.1:4188", session.WorkbenchUrl);

            using (JsonDocument badUrlCmd = JsonDocument.Parse("""{"action":"workbench-url","url":"ftp://bad"}"""))
            {
                GameCommands.Run(session, engine, badUrlCmd.RootElement);
            }
            Assert.Equal("http://127.0.0.1:4188", session.WorkbenchUrl);
            Assert.Contains(session.Notes, n => n.Contains("http://", StringComparison.Ordinal));

            // Start Sample Crypt and check SessionProjection["workbench"].
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);
            using (JsonDocument doc = JsonDocument.Parse(SessionProjection.Build(session).ToJsonString()))
            {
                JsonElement wb = doc.RootElement.GetProperty("workbench");
                Assert.Equal("http://127.0.0.1:4188", wb.GetProperty("url").GetString());
                Assert.Equal("play", wb.GetProperty("screen").GetString());
                Assert.Equal("sample-crypt", wb.GetProperty("module").GetString());
                Assert.Equal("sample-crypt:entrance", wb.GetProperty("area").GetString());
                Assert.Equal(0, wb.GetProperty("x").GetInt32());
                Assert.Equal(2, wb.GetProperty("y").GetInt32());
                Assert.Equal("north", wb.GetProperty("facing").GetString());
            }

            // Jump live from Workbench via debug-goto command.
            using (JsonDocument gotoCmd = JsonDocument.Parse("""{"action":"debug-goto","area":"sample-crypt:entrance","x":3,"y":1,"facing":"east"}"""))
            {
                GameCommands.Run(session, engine, gotoCmd.RootElement);
            }
            Assert.Equal(3, session.Runner!.State.X);
            Assert.Equal(1, session.Runner.State.Y);
            Assert.Equal(Facing.East, session.Runner.State.Facing);

            using (JsonDocument doc = JsonDocument.Parse(SessionProjection.Build(session).ToJsonString()))
            {
                JsonElement wb = doc.RootElement.GetProperty("workbench");
                Assert.Equal(3, wb.GetProperty("x").GetInt32());
                Assert.Equal(1, wb.GetProperty("y").GetInt32());
                Assert.Equal("east", wb.GetProperty("facing").GetString());
            }

            // Trigger an event live from Workbench via debug-event command.
            using (JsonDocument evtCmd = JsonDocument.Parse("""{"action":"debug-event","event":"sample-crypt:guards"}"""))
            {
                GameCommands.Run(session, engine, evtCmd.RootElement);
            }
            Assert.Equal(Screen.Combat, session.Screen);

            using (JsonDocument doc = JsonDocument.Parse(SessionProjection.Build(session).ToJsonString()))
            {
                JsonElement wb = doc.RootElement.GetProperty("workbench");
                Assert.Equal("combat", wb.GetProperty("screen").GetString());
                Assert.False(string.IsNullOrWhiteSpace(wb.GetProperty("activeActor").GetString()));
            }
        });
    }

    [Fact]
    public void RollDraftScoresPopulatesPartyProjectionAndRerollsDeterministically()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            CampaignChoice crypt = Assert.Single(session.Campaigns, c => c.Id == "sample-crypt");

            session.Open(crypt.Bundle, seed: 42);
            Assert.Equal(Screen.Party, session.Screen);
            Assert.NotNull(session.DraftScores);
            Assert.Equal(6, session.DraftScores!.Count);

            Dictionary<string, decimal> firstRoll = new(session.DraftScores);
            using (JsonDocument doc = JsonDocument.Parse(SessionProjection.Build(session).ToJsonString()))
            {
                JsonElement draft = doc.RootElement.GetProperty("draftScores");
                Assert.Equal(1, draft.GetProperty("roll").GetInt32());
                Assert.Equal((double)firstRoll["str"], draft.GetProperty("scores").GetProperty("str").GetDouble());
            }

            // Re-roll via GameCommands ("roll-scores")
            using (JsonDocument cmd = JsonDocument.Parse("""{"action":"roll-scores"}"""))
            {
                GameCommands.Run(session, engine, cmd.RootElement);
            }

            Assert.Equal(2, session.DraftRollNumber);
            Assert.NotNull(session.DraftScores);
            Assert.False(firstRoll.All(kv => session.DraftScores![kv.Key] == kv.Value));
        });
    }

    [Fact]
    public void ObserveAndActDriveRunningGameThroughExplorationAndManualCombat()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });

            // On title screen, observe returns campaigns and allows filtered sections (including absent play/combat sections as null).
            session.Refresh();
            DebugCommandResult titleObs = debug.Observe("campaigns,fight,position");
            Assert.True(titleObs.Succeeded, titleObs.Message);
            using (JsonDocument doc = JsonDocument.Parse(titleObs.Message))
            {
                Assert.Equal("title", doc.RootElement.GetProperty("screen").GetString());
                Assert.True(doc.RootElement.GetProperty("campaigns").GetArrayLength() >= 1);
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("fight").ValueKind);
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("position").ValueKind);
            }

            // A name the projection doesn't have is listed as absent, with the names it does have.
            using (JsonDocument doc = JsonDocument.Parse(debug.Observe("status,definitely_not_a_section").Message))
            {
                Assert.Equal("definitely_not_a_section", Assert.Single(doc.RootElement.GetProperty("absent").EnumerateArray()).GetString());
                Assert.Contains(doc.RootElement.GetProperty("available").EnumerateArray(), name => name.GetString() == "campaigns");
            }

            // Quickstart Sample Crypt and inspect filtered play projection.
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);
            DebugCommandResult playObs = debug.Observe("position,party,log,menu");
            Assert.True(playObs.Succeeded, playObs.Message);
            using (JsonDocument doc = JsonDocument.Parse(playObs.Message))
            {
                Assert.Equal("play", doc.RootElement.GetProperty("screen").GetString());
                Assert.Equal("sample-crypt:entrance", doc.RootElement.GetProperty("position").GetProperty("area").GetString());
                Assert.True(doc.RootElement.GetProperty("party").GetArrayLength() >= 1);
            }

            // Dispatch an exploration play action through tales.act and verify delta.
            DebugCommandResult actTurn = debug.Act("""{"action":"play","command":"left"}""");
            Assert.True(actTurn.Succeeded, actTurn.Message);
            Assert.Equal(Facing.West, session.Runner!.State.Facing);
            using (JsonDocument doc = JsonDocument.Parse(actTurn.Message))
            {
                Assert.Equal("play", doc.RootElement.GetProperty("screen").GetString());
                Assert.Equal(0, doc.RootElement.GetProperty("notes").GetArrayLength());
            }

            // Trigger combat and inspect the full fight observation via tales.observe.
            Assert.True(debug.Event("guards").Succeeded);
            Assert.Equal(Screen.Combat, session.Screen);
            DebugCommandResult fightObs = debug.Observe("fight");
            Assert.True(fightObs.Succeeded, fightObs.Message);
            string actorId;
            using (JsonDocument doc = JsonDocument.Parse(fightObs.Message))
            {
                JsonElement fight = doc.RootElement.GetProperty("fight");
                Assert.Equal("combat", doc.RootElement.GetProperty("screen").GetString());
                JsonElement decision = fight.GetProperty("decision");
                actorId = decision.GetProperty("actorId").GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(actorId));
                Assert.True(decision.GetProperty("actions").GetArrayLength() > 0);
            }

            // End the active fighter's turn via tales.act (manual combat control).
            DebugCommandResult endTurn = debug.Act(JsonSerializer.Serialize(new { action = "combat-end-turn", actor = actorId }));
            Assert.True(endTurn.Succeeded, endTurn.Message);
            using (JsonDocument doc = JsonDocument.Parse(endTurn.Message))
            {
                Assert.True(doc.RootElement.TryGetProperty("combatLogDelta", out _));
            }

            // Invalid JSON, non-object JSON and invalid tales.command.v1 actions return InvalidArguments.
            Assert.Equal(DebugCommandStatus.InvalidArguments, debug.Act("{not json").Status);
            Assert.Equal(DebugCommandStatus.InvalidArguments, debug.Act("[1,2,3]").Status);
            Assert.Equal(DebugCommandStatus.InvalidArguments, debug.Act("""{"action":"bogus-action"}""").Status);
        });
    }

    [Fact]
    public void LiveCommandResolvesOriginsAndQuotesJsonForDebugCommandLine()
    {
        List<PlaytestSession.SessionInfo> sessions =
        [
            new("sess-1", "http://127.0.0.1:8787", 8787, 1001, "alpha", "workbench:sample-crypt", false),
            new("sess-2", "http://127.0.0.1:8788", 8788, 1002, "beta", "workbench:ultima-vale", false),
        ];

        // Explicit origin wins and strips trailing slash.
        (string? origin, string? err) = LiveCommand.ResolveOrigin("http://127.0.0.1:9000/", null, []);
        Assert.Null(err);
        Assert.Equal("http://127.0.0.1:9000", origin);

        // Both --origin and --instance is rejected.
        Assert.NotNull(LiveCommand.ResolveOrigin("http://127.0.0.1:9000", "alpha", sessions).Error);

        // Zero sessions gives an actionable error.
        Assert.Contains("rusty dev --live-debug", LiveCommand.ResolveOrigin(null, null, []).Error, StringComparison.Ordinal);

        // Exactly one session auto-selects it.
        (string? single, string? singleErr) = LiveCommand.ResolveOrigin(null, null, [sessions[0]]);
        Assert.Null(singleErr);
        Assert.Equal("http://127.0.0.1:8787", single);

        // Multiple sessions without selector fails clearly; --instance disambiguates by instance, id or label.
        Assert.Contains("Multiple", LiveCommand.ResolveOrigin(null, null, sessions).Error, StringComparison.Ordinal);
        Assert.Equal("http://127.0.0.1:8788", LiveCommand.ResolveOrigin(null, "beta", sessions).Origin);
        Assert.Equal("http://127.0.0.1:8787", LiveCommand.ResolveOrigin(null, "sess-1", sessions).Origin);
        Assert.Equal("http://127.0.0.1:8788", LiveCommand.ResolveOrigin(null, "workbench:ultima-vale", sessions).Origin);

        // JSON payload quoted with QuoteDebugArg round-trips cleanly through Engine's DebugCommandLine tokenizer.
        string json = """{"action":"play","command":"say \"hello\\world\""}""";
        string line = $"tales.act {LiveCommand.QuoteDebugArg(json)}";
        Assert.True(DebugCommandLine.TryTokenize(line, out string[] tokens, out string? tokenError), tokenError);
        Assert.Equal(["tales.act", json], tokens);

        // CLI argument validation for `tales live act` rejects malformed JSON before contacting any server.
        StringWriter buffer = new();
        int exit = TalesCli.Run(["live", "act", "{bad-json", "--json"], buffer, Rules.RepositoryRoot);
        Assert.Equal(TalesCli.Usage, exit);
        Assert.Contains("\"ok\": false", buffer.ToString(), StringComparison.Ordinal);
    }
}
