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
/// Verifies experimental pair-gaming / sherpa mode (#11369): agent-as-leader with
/// preserved Host character ownership, unified /command &amp; combatmode toggles,
/// local table chat + chat wakes without self-echo, player-scoped seat observation,
/// and per-session <c>tales notes</c> mini-wiki storage/search.
/// </summary>
public sealed class PairGamingTests
{
    [Fact]
    public void SherpaLeadsWhileHostKeepsOwnCharactersCanToggleCombatModeAndChatWakesFire()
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

            // Joining a sherpa claims character 2 for sherpa while leaving remaining characters explicitly owned by Host.
            Assert.True(debug.SeatJoin("sherpa", "2").Succeeded);
            Assert.True(debug.SeatLead("sherpa").Succeeded);

            Seat hostSeat = session.Table!.SeatOf(PartyTable.HostMember)!;
            Seat sherpaSeat = session.FindExternalSeat("sherpa")!;
            Assert.Equal(sherpaSeat.Member, session.Table.Leader);
            Assert.Contains(0, hostSeat.Characters);
            Assert.DoesNotContain(1, hostSeat.Characters);
            Assert.Equal([1], sherpaSeat.Characters);
            Assert.Equal(PartyTable.HostMember, session.Table.OwnerOf(0));
            Assert.Equal(sherpaSeat.Member, session.Table.OwnerOf(1));

            // Sherpa (as Leader) can move the party; Host is refused movement while not leading.
            using (JsonDocument moved = JsonDocument.Parse(debug.SeatPlay("sherpa", "right").Message))
            {
                Assert.True(moved.RootElement.GetProperty("accepted").GetBoolean());
            }

            // Leading-slash `/combatmode auto` toggles only Host's owned characters, leaving sherpa manual.
            Assert.True(debug.Play("/combatmode auto").Succeeded);
            Assert.Equal(CombatControlMode.Automatic, session.Runner!.State.Party[0].CombatControlPreference);
            Assert.Equal(CombatControlMode.Manual, session.Runner.State.Party[1].CombatControlPreference);

            // Toggle Host back to manual (default style).
            Assert.True(debug.Play("/combatmode manual").Succeeded);
            Assert.Equal(CombatControlMode.Manual, session.Runner.State.Party[0].CombatControlPreference);

            // Sherpa cannot change Host's character combat mode.
            using (JsonDocument denied = JsonDocument.Parse(debug.SeatPlay("sherpa", "combatmode auto 1").Message))
            {
                Assert.False(denied.RootElement.GetProperty("accepted").GetBoolean());
                Assert.Contains("isn't yours", denied.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
            }

            // Human sends table chat -> lands in TableChat, SessionProjection["tableChat"], and TurnWake.LastChatWake.
            Assert.True(debug.Play("say Let's buy staffs for an all-sticks party.").Succeeded);
            Assert.Single(session.TableChat);
            Assert.Equal("Host", session.TableChat[0].From);
            Assert.NotNull(session.Wake.LastChatWake);
            Assert.Equal("chat", session.Wake.LastChatWake!.Kind);
            Assert.Equal("Host", session.Wake.LastChatWake.Actor);
            Assert.Contains("all-sticks", session.Wake.LastChatWake.Summary);

            // Watch seat filter wakes sherpa on Host's chat, but ignores sherpa's own chat echo.
            JsonObject hostChatWake = session.Wake.LastChatWake.ToJson();
            Assert.True(LiveCommand.MatchesSeatFilter("sherpa", hostChatWake));

            using (JsonDocument reply = JsonDocument.Parse(debug.SeatPlay("sherpa", "say Bold call—checking funds first!").Message))
            {
                Assert.True(reply.RootElement.GetProperty("accepted").GetBoolean());
            }

            JsonObject sherpaChatWake = session.Wake.LastChatWake!.ToJson();
            Assert.Equal("sherpa", (string?)sherpaChatWake["actor"]);
            Assert.False(LiveCommand.MatchesSeatFilter("sherpa", sherpaChatWake));

            // Player-scoped seat-observe excludes workbench/dev metadata and includes PlayerMap + chat + leader status.
            DebugCommandResult obs = debug.SeatObserve("sherpa", "summary");
            Assert.True(obs.Succeeded);
            using (JsonDocument doc = JsonDocument.Parse(obs.Message))
            {
                JsonElement root = doc.RootElement;
                Assert.Equal("sherpa", root.GetProperty("seat").GetString());
                Assert.True(root.GetProperty("isLeader").GetBoolean());
                Assert.False(root.TryGetProperty("workbench", out _));
                Assert.False(root.TryGetProperty("modules", out _));
                Assert.True(root.TryGetProperty("map", out _));
                Assert.Equal(2, root.GetProperty("chat").GetArrayLength());
                Assert.Single(root.GetProperty("ownedCharacters").EnumerateArray());
            }

            // A seat can't read dev-only sections or the seed, which would tell it every roll to come, by name or with "all" (#12083).
            using (JsonDocument named = JsonDocument.Parse(debug.SeatObserve("sherpa", "workbench,seed,hud").Message))
            {
                Assert.Equal(["workbench", "seed"], named.RootElement.GetProperty("absent").EnumerateArray().Select(name => name.GetString()));
                Assert.Equal(JsonValueKind.Null, named.RootElement.GetProperty("seed").ValueKind);
                Assert.Equal(JsonValueKind.Array, named.RootElement.GetProperty("hud").ValueKind);
            }

            using (JsonDocument all = JsonDocument.Parse(debug.SeatObserve("sherpa", "all").Message))
            {
                Assert.False(all.RootElement.TryGetProperty("seed", out _));
                Assert.False(all.RootElement.TryGetProperty("workbench", out _));
            }

            // Passing lead back to Host works cleanly.
            Assert.True(debug.SeatLead("host").Succeeded);
            Assert.Equal(PartyTable.HostMember, session.Table.Leader);
            session.Wake.Dispose();
        });
    }

    [Fact]
    public void TalesNotesProvidesPerSessionMarkdownMiniWikiWithTagsAndSearch()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"tales-notes-{Guid.NewGuid():N}");
        try
        {
            static (int Code, string Out) RunCli(params string[] args)
            {
                using StringWriter writer = new();
                int code = TalesCli.Run(args, writer, Environment.CurrentDirectory);
                return (code, writer.ToString());
            }

            // Create two tagged notes in session "run-a" and one in "run-b".
            (int c1, string o1) = RunCli("notes", "set", "all-sticks-plan", "Need 3 more quarterstaffs at Outfitter.", "--tag", "goal,shopping", "--session", "run-a", "--dir", tempRoot, "--json");
            Assert.Equal(TalesCli.Ok, c1);
            using (JsonDocument doc = JsonDocument.Parse(o1))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("created").GetBoolean());
            }

            // Append additional detail & merge tags.
            (int c2, _) = RunCli("notes", "set", "all-sticks-plan", "Check crypt entrance for free loot first.", "--append", "--tag", "dungeon", "--session", "run-a", "--dir", tempRoot);
            Assert.Equal(TalesCli.Ok, c2);

            (int c3, _) = RunCli("notes", "set", "npc-clues", "Wanderer mentioned a loose flagstone.", "--tag", "clue", "--session", "run-a", "--dir", tempRoot);
            Assert.Equal(TalesCli.Ok, c3);

            (int c4, _) = RunCli("notes", "set", "other-session-note", "Quarterstaffs are unrelated here.", "--session", "run-b", "--dir", tempRoot);
            Assert.Equal(TalesCli.Ok, c4);

            // Read back note and verify appended body & merged tags.
            (int cGet, string oGet) = RunCli("notes", "get", "all-sticks-plan", "--session", "run-a", "--dir", tempRoot, "--json");
            Assert.Equal(TalesCli.Ok, cGet);
            using (JsonDocument doc = JsonDocument.Parse(oGet))
            {
                JsonElement note = doc.RootElement.GetProperty("note");
                Assert.Contains("Need 3 more quarterstaffs", note.GetProperty("body").GetString());
                Assert.Contains("Check crypt entrance", note.GetProperty("body").GetString());
                List<string> tags = note.GetProperty("tags").EnumerateArray().Select(e => e.GetString()!).ToList();
                Assert.Contains("goal", tags);
                Assert.Contains("shopping", tags);
                Assert.Contains("dungeon", tags);
            }

            // Tag editing (+/-) updates frontmatter without touching body.
            (int cTag, _) = RunCli("notes", "tag", "all-sticks-plan", "+priority", "-shopping", "--session", "run-a", "--dir", tempRoot);
            Assert.Equal(TalesCli.Ok, cTag);

            // Filter list by tag.
            (int cList, string oList) = RunCli("notes", "list", "--tag", "priority", "--session", "run-a", "--dir", tempRoot, "--json");
            Assert.Equal(TalesCli.Ok, cList);
            using (JsonDocument doc = JsonDocument.Parse(oList))
            {
                JsonElement single = Assert.Single(doc.RootElement.GetProperty("notes").EnumerateArray());
                Assert.Equal("all-sticks-plan", single.GetProperty("name").GetString());
            }

            // Search stays scoped to session "run-a" and finds body snippet.
            (int cSearch, string oSearch) = RunCli("notes", "search", "quarterstaffs", "--session", "run-a", "--dir", tempRoot, "--json");
            Assert.Equal(TalesCli.Ok, cSearch);
            using (JsonDocument doc = JsonDocument.Parse(oSearch))
            {
                JsonElement hit = Assert.Single(doc.RootElement.GetProperty("matches").EnumerateArray());
                Assert.Equal("all-sticks-plan", hit.GetProperty("name").GetString());
                Assert.NotEmpty(hit.GetProperty("snippets").EnumerateArray());
            }

            // Sessions listing shows both notebooks.
            (int cSess, string oSess) = RunCli("notes", "sessions", "--dir", tempRoot, "--json");
            Assert.Equal(TalesCli.Ok, cSess);
            using (JsonDocument doc = JsonDocument.Parse(oSess))
            {
                Assert.Equal(2, doc.RootElement.GetProperty("sessions").GetArrayLength());
            }

            // Delete removes only the named note.
            (int cDel, _) = RunCli("notes", "delete", "npc-clues", "--session", "run-a", "--dir", tempRoot);
            Assert.Equal(TalesCli.Ok, cDel);
            (int cMissing, _) = RunCli("notes", "get", "npc-clues", "--session", "run-a", "--dir", tempRoot);
            Assert.Equal(TalesCli.Invalid, cMissing);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
