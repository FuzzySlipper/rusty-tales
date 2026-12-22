using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Combat;
using RustyTales.Game;

namespace RustyTales.Tests;

/// <summary>
/// Verifies Slice 3 external-agent co-op/companion seats (#11366): attaching to
/// <see cref="PartyTable"/> from a solo session, permission/stale-turn gating,
/// table chat, menu voting, combat turn ownership, and graceful disconnect/rejoin.
/// </summary>
public sealed class ExternalSeatTests
{
    [Fact]
    public void ExternalSeatJoinsSoloSessionClaimsCharacterEnforcesPermissionsAndHandsBackOnDisconnect()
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
            Assert.Null(session.Table);
            Assert.True(session.Runner!.State.Party.Count >= 2);

            // Attaching an external seat bootstraps a local PartyTable with Host + external seat.
            DebugCommandResult joined = debug.SeatJoin("companion", "2");
            Assert.True(joined.Succeeded);
            Assert.NotNull(session.Table);
            Seat? bot = session.FindExternalSeat("companion");
            Assert.NotNull(bot);
            Assert.True(bot!.External);
            Assert.True(bot.Connected);
            Assert.Equal([1], bot.Characters);
            Assert.Equal(bot.Member, session.Table!.OwnerOf(1));
            Assert.Equal(PartyTable.HostMember, session.Table.OwnerOf(0));

            // External seat is refused host-only and leader-only actions.
            using (JsonDocument saveReply = JsonDocument.Parse(debug.SeatPlay("companion", "save").Message))
            {
                Assert.False(saveReply.RootElement.GetProperty("accepted").GetBoolean());
                Assert.Contains("host", saveReply.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
            }

            using (JsonDocument moveReply = JsonDocument.Parse(debug.SeatPlay("companion", "forward").Message))
            {
                Assert.False(moveReply.RootElement.GetProperty("accepted").GetBoolean());
                Assert.Contains("leader", moveReply.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
            }

            // Table chat (`say`) works without a P2P hosted session and lands in TableChat + chatDelta.
            using (JsonDocument chatReply = JsonDocument.Parse(debug.SeatPlay("companion", "say Ready on the flank.").Message))
            {
                Assert.True(chatReply.RootElement.GetProperty("accepted").GetBoolean());
                string delta = Assert.Single(chatReply.RootElement.GetProperty("chatDelta").EnumerateArray()).GetString()!;
                Assert.Equal("companion: Ready on the flank.", delta);
                Assert.Single(session.TableChat);
            }

            // Trigger a fight and verify per-character ownership + stale-turn refusal.
            Assert.True(debug.Event("guards").Succeeded);
            Assert.Equal(Screen.Combat, session.Screen);
            Assert.NotNull(session.Combat);
            Assert.NotNull(session.CombatMetadata);

            string hostActorId = session.CombatMetadata!.Participants.First(p => p.PartyIndex(session.Runner!.State) == 0).Id;
            string botActorId = session.CombatMetadata.Participants.First(p => p.PartyIndex(session.Runner!.State) == 1).Id;

            // Advance until either Host or companion is active, then verify wrong-owner refusal.
            int safety = 0;
            while (session.Screen == Screen.Combat
                && session.Combat!.Phase != CombatPhase.Ended
                && session.Combat.ActiveActorId != botActorId
                && safety++ < 8)
            {
                string active = session.Combat.ActiveActorId!;
                // Companion cannot command a fighter owned by Host.
                if (active == hostActorId)
                {
                    using JsonDocument wrongOwner = JsonDocument.Parse(
                        debug.SeatAct("companion", JsonSerializer.Serialize(new { action = "combat-end-turn", actor = hostActorId })).Message);
                    Assert.False(wrongOwner.RootElement.GetProperty("accepted").GetBoolean());
                    Assert.Contains("isn't yours", wrongOwner.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
                }

                // Host ends its fighter's turn.
                Assert.True(debug.Play("end").Succeeded);
            }

            Assert.Equal(Screen.Combat, session.Screen);
            Assert.Equal(botActorId, session.Combat!.ActiveActorId);
            Assert.Equal("companion", session.Wake.Current?.Seat);

            // Stale seenTurnId (0 < DecisionSince) is refused cleanly.
            using (JsonDocument staleReply = JsonDocument.Parse(
                debug.SeatAct("companion", JsonSerializer.Serialize(new { action = "combat-end-turn", actor = botActorId, seenTurnId = 0 })).Message))
            {
                Assert.False(staleReply.RootElement.GetProperty("accepted").GetBoolean());
                Assert.Contains("moved on", staleReply.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
            }

            // Companion can act on its own fighter via seat-play (`end`).
            ulong currentTurn = session.Wake.Current!.TurnId;
            using (JsonDocument okReply = JsonDocument.Parse(
                debug.SeatAct("companion", JsonSerializer.Serialize(new { action = "combat-end-turn", actor = botActorId, seenTurnId = currentTurn })).Message))
            {
                Assert.True(okReply.RootElement.GetProperty("accepted").GetBoolean());
            }

            // Advance back to companion's turn (or stay in combat) and test mid-fight disconnect:
            // `seat leave` puts companion's character on Core automatic control so combat never softlocks.
            safety = 0;
            while (session.Screen == Screen.Combat
                && session.Combat!.Phase != CombatPhase.Ended
                && session.Combat.ActiveActorId != botActorId
                && safety++ < 8)
            {
                Assert.True(debug.Play("end").Succeeded);
            }

            Assert.True(debug.SeatLeave("companion").Succeeded);
            Assert.False(bot.Connected);
            Assert.Contains(1, session.Table.Covered);
            if (session.Screen == Screen.Combat && session.Combat!.Phase != CombatPhase.Ended)
            {
                // Companion's fighter is no longer stuck waiting for manual input.
                Assert.NotEqual(botActorId, session.Combat.ActiveActorId);
            }

            // Rejoining restores ownership and manual control.
            Assert.True(debug.SeatJoin("companion", "none").Succeeded);
            Assert.True(bot.Connected);
            Assert.DoesNotContain(1, session.Table.Covered);
            Assert.Equal([1], bot.Characters);

            // Removing the only external seat cleans up the solo PartyTable.
            Assert.True(debug.SeatRemove("companion").Succeeded);
            Assert.Null(session.Table);
            session.Wake.Dispose();
        });
    }

    [Fact]
    public void ExternalSeatParticipatesInMenuVoting()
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
            Assert.True(debug.SeatJoin("scout", "2").Succeeded);

            // Trigger an authored menu event and verify shared voting.
            Assert.True(debug.Event("altar").Succeeded);

            Assert.NotEmpty(session.Runner!.Choices.Options());
            Assert.Equal("voters", session.Wake.Current?.Seat);

            // Companion's vote is recorded without resolving the menu until Host also votes or calls decide.
            using (JsonDocument voteReply = JsonDocument.Parse(debug.SeatPlay("scout", "choose 1").Message))
            {
                Assert.True(voteReply.RootElement.GetProperty("accepted").GetBoolean());
            }

            Assert.NotEmpty(session.Runner.Choices.Options());
            Assert.Single(session.Table!.Votes);

            // Host voting settles the menu immediately.
            Assert.True(debug.Play("choose 1").Succeeded);
            Assert.Empty(session.Table.Votes);
            session.Wake.Dispose();
        });
    }

    [Fact]
    public void LiveWatchSeatFilterMatchesOwnSeatAndSharedMenuVotes()
    {
        JsonObject botTurn = new() { ["seat"] = "companion", ["kind"] = "combat-action" };
        JsonObject hostTurn = new() { ["seat"] = "Host", ["kind"] = "combat-action" };
        JsonObject menuVote = new() { ["seat"] = "voters", ["kind"] = "menu" };
        JsonObject soloTurn = new() { ["seat"] = null, ["kind"] = "play" };

        Assert.True(LiveCommand.MatchesSeatFilter(null, hostTurn));
        Assert.True(LiveCommand.MatchesSeatFilter("companion", botTurn));
        Assert.True(LiveCommand.MatchesSeatFilter("COMPANION", botTurn));
        Assert.True(LiveCommand.MatchesSeatFilter("companion", menuVote));
        Assert.False(LiveCommand.MatchesSeatFilter("companion", hostTurn));
        Assert.False(LiveCommand.MatchesSeatFilter("companion", soloTurn));
    }
}
