using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Game;

namespace RustyTales.Tests;

/// <summary>
/// Verifies per-session command recording (<see cref="SessionRecorder"/>),
/// <c>tales.history</c>, and deterministic synthetic <c>tales play</c> replay
/// export via <c>tales replay list|export</c> (#11491).
/// </summary>
public sealed class SessionRecorderTests
{
    [Fact]
    public void LiveSessionRecordingExportsDeterministicReplayScriptThatPassesTalesPlay()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        string sessionsDir = Path.Combine(scratch.Root, "sessions");
        string scriptOut = Path.Combine(scratch.Root, "replay.script");
        string? sessionLogPath = null;
        string finalArea = "";
        int finalX = -1;
        int finalY = -1;
        string finalFacing = "";
        long finalSteps = -1;
        List<decimal> liveXp = [];
        List<decimal?> liveHp = [];

        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                GameSession session = new(library);
                session.Recorder.LogDirectory = sessionsDir;
                TalesDebugModule debug = new(session, engine, () => { });

                Assert.True(debug.Start("sample-crypt", "7").Succeeded);
                Assert.True(session.Recorder.Active);
                Assert.NotNull(session.Recorder.LogPath);
                Assert.True(File.Exists(session.Recorder.LogPath));
                Assert.Equal(session.Runner!.State.Party.Count, session.Recorder.PartyFiles.Count);
                sessionLogPath = session.Recorder.LogPath;

                // Exploration commands including one intentional refusal (wall west) and a menu choice.
                string[] steps =
                [
                    "look",
                    "left",
                    "forward", // refused: wall west
                    "right",
                    "forward",
                    "forward",
                    "right",
                    "forward",
                    "forward",
                    "forward",
                    "right",
                    "forward", // barred_door menu
                    "choose 1",
                    "forward", // enters guards combat
                ];

                foreach (string step in steps)
                {
                    Assert.True(debug.Play(step).Succeeded, $"Failed play step '{step}'.");
                }

                Assert.Equal(Screen.Combat, session.Screen);
                Assert.NotNull(session.Combat);
                Assert.NotEqual(CombatPhase.Ended, session.Combat!.Phase);

                // Take one explicit manual combat turn, then hand the party to auto-combat to finish the fight.
                Assert.True(debug.Play("end").Succeeded);
                if (session.Screen == Screen.Combat && session.Combat!.Phase != CombatPhase.Ended)
                {
                    Assert.True(debug.Play("combatmode auto").Succeeded);
                }

                // Finish acknowledging the combat screen.
                Assert.True(debug.Play("continue").Succeeded);
                Assert.Equal(Screen.Play, session.Screen);

                // Verify tales.history exposes recorded commands and refusal counts.
                DebugCommandResult historyAll = debug.History("all", "all");
                Assert.True(historyAll.Succeeded);
                using (JsonDocument historyDoc = JsonDocument.Parse(historyAll.Message))
                {
                    Assert.True(historyDoc.RootElement.GetProperty("active").GetBoolean());
                    Assert.Equal(1, historyDoc.RootElement.GetProperty("refusals").GetInt32());
                    Assert.True(historyDoc.RootElement.GetProperty("total").GetInt32() >= steps.Length + 2);
                }

                DebugCommandResult historyRefusals = debug.History("20", "refusals");
                Assert.True(historyRefusals.Succeeded);
                using (JsonDocument refusalDoc = JsonDocument.Parse(historyRefusals.Message))
                {
                    JsonElement refusalEntry = Assert.Single(refusalDoc.RootElement.GetProperty("entries").EnumerateArray());
                    Assert.False(refusalEntry.GetProperty("accepted").GetBoolean());
                    Assert.Contains("wall", refusalEntry.GetProperty("refusal").GetString(), StringComparison.OrdinalIgnoreCase);
                }

                CampaignState state = session.Runner!.State;
                finalArea = state.Area.QualifiedId;
                finalX = state.X;
                finalY = state.Y;
                finalFacing = Facings.Name(state.Facing);
                finalSteps = state.ElapsedSteps;
                liveXp = state.Party.Select(member => member.Experience).ToList();
                liveHp = state.Party.Select(member => member.Tracks.TryGetValue("hp", out var track) ? track.Current : null).ToList();
            });
        }

        Assert.NotNull(sessionLogPath);

        // `tales replay list --dir <sessionsDir> --json` finds the recorded session.
        using (StringWriter listOut = new())
        {
            int listCode = TalesCli.Run(["replay", "list", "--dir", sessionsDir, "--json"], listOut, Rules.RepositoryRoot);
            Assert.Equal(TalesCli.Ok, listCode);
            using JsonDocument listDoc = JsonDocument.Parse(listOut.ToString());
            Assert.True(listDoc.RootElement.GetProperty("ok").GetBoolean());
            JsonElement item = Assert.Single(listDoc.RootElement.GetProperty("sessions").EnumerateArray());
            Assert.Equal("sample-crypt", item.GetProperty("campaignId").GetString());
            Assert.Equal("7", item.GetProperty("seed").GetString());
            Assert.Equal(1, item.GetProperty("refusals").GetInt32());
        }

        // `tales replay export latest` writes a clean script skipping the refused command.
        List<string> partyFiles;
        using (StringWriter exportOut = new())
        {
            int exportCode = TalesCli.Run(
                ["replay", "export", "latest", "--dir", sessionsDir, "--out", scriptOut, "--json"],
                exportOut,
                Rules.RepositoryRoot);
            Assert.Equal(TalesCli.Ok, exportCode);
            using JsonDocument exportDoc = JsonDocument.Parse(exportOut.ToString());
            Assert.True(exportDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, exportDoc.RootElement.GetProperty("skippedRefusals").GetInt32());
            Assert.Equal(scriptOut, exportDoc.RootElement.GetProperty("scriptPath").GetString());
            partyFiles = exportDoc.RootElement.GetProperty("partyFiles")
                .EnumerateArray()
                .Select(el => el.GetString()!)
                .ToList();
            Assert.NotEmpty(partyFiles);
            Assert.All(partyFiles, path => Assert.True(File.Exists(path)));
            Assert.Contains("--fail-on-refusal", exportDoc.RootElement.GetProperty("playCommand").GetString());
        }

        // Replaying the exported script through `tales play --fail-on-refusal` succeeds and reproduces exact state!
        string replaySavePath = Path.Combine(scratch.Root, "replay-end.json");
        using StringWriter playOut = new();
        int playCode = TalesCli.Run(
            [
                "play",
                "--campaign", Path.Combine(Rules.RepositoryRoot, "modules", "sample-crypt"),
                "--party", string.Join(',', partyFiles),
                "--seed", "7",
                "--combat-control", "manual",
                "--script", scriptOut,
                "--save", replaySavePath,
                "--fail-on-refusal",
                "--json",
            ],
            playOut,
            Rules.RepositoryRoot);
        Assert.Equal(TalesCli.Ok, playCode);

        using JsonDocument playDoc = JsonDocument.Parse(playOut.ToString());
        Assert.True(playDoc.RootElement.GetProperty("ok").GetBoolean());
        JsonElement position = playDoc.RootElement.GetProperty("position");
        Assert.Equal(finalArea, position.GetProperty("area").GetString());
        Assert.Equal(finalX, position.GetProperty("x").GetInt32());
        Assert.Equal(finalY, position.GetProperty("y").GetInt32());
        Assert.Equal(finalFacing, position.GetProperty("facing").GetString());

        using JsonDocument saveDoc = JsonDocument.Parse(File.ReadAllText(replaySavePath));
        JsonElement replayState = saveDoc.RootElement;
        Assert.Equal(finalSteps, replayState.GetProperty("sections").GetProperty("clock").GetProperty("state").GetProperty("steps").GetInt64());

        JsonElement partyState = replayState.GetProperty("sections").GetProperty("party").GetProperty("state");
        Dictionary<string, JsonElement> characters = partyState.GetProperty("characters").EnumerateArray()
            .ToDictionary(character => character.GetProperty("id").GetString()!);
        List<JsonElement> members = partyState.GetProperty("parties")[0].GetProperty("members").EnumerateArray()
            .Select(id => characters[id.GetString()!]).ToList();
        List<decimal> replayXp = members
            .Select(member => member.GetProperty("experience").GetDecimal())
            .ToList();
        Assert.Equal(liveXp, replayXp);

        List<decimal?> replayHp = members
            .Select(member => member.GetProperty("tracks").TryGetProperty("hp", out JsonElement hpEl)
                ? (decimal?)hpEl.GetProperty("current").GetDecimal()
                : null)
            .ToList();
        Assert.Equal(liveHp, replayHp);
    }

    [Fact]
    public void BranchFilteringSeparatesReloadedAttemptsAndIncludeRefusedFlag()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        string sessionsDir = Path.Combine(scratch.Root, "sessions");
        string? logPath = null;

        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                GameSession session = new(library);
                session.Recorder.LogDirectory = sessionsDir;
                TalesDebugModule debug = new(session, engine, () => { });

                Assert.True(debug.Start("sample-crypt", "2").Succeeded);
                logPath = session.Recorder.LogPath;

                // Branch 0: one accepted command + one refused command.
                Assert.True(debug.Play("look").Succeeded);
                Assert.True(debug.Play("left").Succeeded);
                Assert.True(debug.Play("forward").Succeeded); // refused: wall west

                // Simulate a save reload branching into branch 1.
                session.Recorder.MarkBranch("load", "slot-1");
                Assert.Equal(1, session.Recorder.CurrentBranch);

                // Branch 1: clean accepted move.
                Assert.True(debug.Play("right").Succeeded);
                Assert.True(debug.Play("forward").Succeeded);
            });
        }

        Assert.NotNull(logPath);

        // Default export (--branch latest) returns only branch 1 lines.
        using (StringWriter latestOut = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["replay", "export", logPath!, "--json"], latestOut, Rules.RepositoryRoot));
            using JsonDocument doc = JsonDocument.Parse(latestOut.ToString());
            Assert.Equal("1", doc.RootElement.GetProperty("branch").GetString());
            string[] lines = doc.RootElement.GetProperty("scriptLines").EnumerateArray().Select(el => el.GetString()!).ToArray();
            Assert.Equal(["right", "forward"], lines);
        }

        // --branch 0 substitutes `status` for the refused play command by default (preserving RNG scope).
        using (StringWriter b0Out = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["replay", "export", logPath!, "--branch", "0", "--json"], b0Out, Rules.RepositoryRoot));
            using JsonDocument doc = JsonDocument.Parse(b0Out.ToString());
            Assert.Equal(1, doc.RootElement.GetProperty("skippedRefusals").GetInt32());
            string[] lines = doc.RootElement.GetProperty("scriptLines").EnumerateArray().Select(el => el.GetString()!).ToArray();
            Assert.Equal(["look", "left", "status"], lines);
        }

        // --branch 0 --no-preserve-rng strips the refusal completely.
        using (StringWriter b0RawOut = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["replay", "export", logPath!, "--branch", "0", "--no-preserve-rng", "--json"], b0RawOut, Rules.RepositoryRoot));
            using JsonDocument doc = JsonDocument.Parse(b0RawOut.ToString());
            Assert.Equal(1, doc.RootElement.GetProperty("skippedRefusals").GetInt32());
            string[] lines = doc.RootElement.GetProperty("scriptLines").EnumerateArray().Select(el => el.GetString()!).ToArray();
            Assert.Equal(["look", "left"], lines);
        }

        // --branch all --include-refused returns every recorded script line across branches.
        using (StringWriter allOut = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["replay", "export", logPath!, "--branch", "all", "--include-refused", "--json"], allOut, Rules.RepositoryRoot));
            using JsonDocument doc = JsonDocument.Parse(allOut.ToString());
            Assert.Equal("all", doc.RootElement.GetProperty("branch").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("skippedRefusals").GetInt32());
            string[] lines = doc.RootElement.GetProperty("scriptLines").EnumerateArray().Select(el => el.GetString()!).ToArray();
            Assert.Equal(["look", "left", "forward", "right", "forward"], lines);
        }
    }

    [Fact]
    public void SessionRecorderCapturesHostedChatAndSettledMenuVotesCleanly()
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

            Assert.True(debug.Start("sample-crypt", "3").Succeeded);
            Assert.True(debug.SeatJoin("sherpa", "2").Succeeded);

            // Chat is recorded in JSONL history with empty scriptLines (so replay skips prose).
            Assert.True(debug.SeatPlay("sherpa", "say Checking the east hall.").Succeeded);

            // Walk to barred_door menu at [3, 1].
            foreach (string cmd in new[] { "forward", "forward", "right", "forward", "forward", "forward", "right", "forward" })
            {
                Assert.True(debug.Play(cmd).Succeeded);
            }

            Assert.NotNull(session.Runner!.State.PendingMenu);

            // First vote does not settle; second vote settles and records ["choose 1"] once.
            Assert.True(debug.Play("choose 1").Succeeded);
            Assert.NotNull(session.Runner.State.PendingMenu);
            Assert.True(debug.SeatPlay("sherpa", "choose 1").Succeeded);
            Assert.Null(session.Runner.State.PendingMenu);

            RecordedCommand chatEntry = Assert.Single(session.Recorder.Entries, entry => entry.Action == "chat");
            Assert.Equal("sherpa", chatEntry.Seat);
            Assert.Empty(chatEntry.ScriptLines);
            Assert.True(chatEntry.Accepted);

            List<string> chooseLines = session.Recorder.Entries
                .SelectMany(entry => entry.ScriptLines)
                .Where(line => line.StartsWith("choose ", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(["choose 1"], chooseLines);
        });
    }

    [Fact]
    public void ReplayWatchRangeMilestoneAndWorkspaceHelpersValidateCleanly()
    {
        // SliceRange clamping & error cases
        Assert.Equal((0, 50, null), ReplayCommand.SliceRange(50, 0, null));
        Assert.Equal((10, 25, null), ReplayCommand.SliceRange(50, 10, 25));
        Assert.Equal((10, 50, null), ReplayCommand.SliceRange(50, 10, 999));
        Assert.NotNull(ReplayCommand.SliceRange(50, 60, null).Error);
        Assert.NotNull(ReplayCommand.SliceRange(50, 20, 10).Error);

        // DetectMilestone classifies area, screen, combat-round, and ending transitions
        var s0 = new ReplayCommand.WatchStateSnapshot("play", "town", 1, 1, "north", null, false);
        var sWalk = new ReplayCommand.WatchStateSnapshot("play", "town", 1, 2, "north", null, false);
        var sArea = new ReplayCommand.WatchStateSnapshot("play", "dungeon", 0, 0, "east", null, false);
        var sCombat1 = new ReplayCommand.WatchStateSnapshot("combat", "dungeon", 0, 0, "east", 1, false);
        var sCombat2 = new ReplayCommand.WatchStateSnapshot("combat", "dungeon", 0, 0, "east", 2, false);
        var sEnd = new ReplayCommand.WatchStateSnapshot("end", "dungeon", 0, 0, "east", null, true);

        Assert.Null(ReplayCommand.DetectMilestone(s0, sWalk));
        Assert.Equal("area:dungeon", ReplayCommand.DetectMilestone(sWalk, sArea));
        Assert.Equal("screen:combat", ReplayCommand.DetectMilestone(sArea, sCombat1));
        Assert.Equal("combat-round:2", ReplayCommand.DetectMilestone(sCombat1, sCombat2));
        Assert.Equal("ended", ReplayCommand.DetectMilestone(sCombat2, sEnd));

        // InferWorkspaceRoot resolves <workspace>/modules/<campaign> -> <workspace>
        string sampleCampaign = Path.Combine(Rules.RepositoryRoot, "modules", "sample-crypt");
        Assert.Equal(Path.GetFullPath(Rules.RepositoryRoot), ReplayCommand.InferWorkspaceRoot(sampleCampaign));
        Assert.Null(ReplayCommand.InferWorkspaceRoot(Rules.RepositoryRoot));

        // CLI argument checks for `tales replay watch`
        using StringWriter badFpsOut = new();
        Assert.Equal(TalesCli.Usage, TalesCli.Run(["replay", "watch", "latest", "--fps", "0"], badFpsOut, Rules.RepositoryRoot));

        using StringWriter missingOut = new();
        Assert.Equal(TalesCli.Invalid, TalesCli.Run(["replay", "watch", "nonexistent-session-xyz", "--json"], missingOut, Rules.RepositoryRoot));
    }
}
