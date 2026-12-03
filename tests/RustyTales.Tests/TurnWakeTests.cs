using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Core.Combat;
using RustyTales.Game;

namespace RustyTales.Tests;

/// <summary>
/// Verifies Slice 2 outbound turn wake hooks (#11365): monotonic <see cref="PendingTurn"/>
/// tracking, strict loopback URL validation, and non-blocking Engine HTTP wake delivery.
/// </summary>
public sealed class TurnWakeTests
{
    [Fact]
    public void TurnWakeTracksMonotonicTurnsAndValidatesLoopbackUrls()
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

            // Non-loopback and non-HTTP URLs are refused.
            Assert.Equal(DebugCommandStatus.InvalidArguments, debug.Wake("https://example.com/wake").Status);
            Assert.Equal(DebugCommandStatus.InvalidArguments, debug.Wake("ftp://127.0.0.1:9999/wake").Status);

            // Title screen starts at turnId 1 and stays idempotent when observed again.
            PendingTurn t1 = session.Wake.Observe(session);
            Assert.Equal(1UL, t1.TurnId);
            Assert.Equal("title", t1.Kind);
            Assert.Equal(1UL, session.Wake.Observe(session).TurnId);

            // Starting a campaign advances turnId and reports play kind.
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);
            PendingTurn tPlay = session.Wake.Observe(session);
            Assert.True(tPlay.TurnId > t1.TurnId);
            Assert.Equal("play", tPlay.Kind);
            Assert.Equal("sample-crypt:crypt", tPlay.Campaign);

            // Hosted table populates seat ownership on pendingTurn.
            PartyTable table = new();
            table.Join(PartyTable.HostMember, "host-key", "Patch");
            table.Claim(PartyTable.HostMember, 0);
            session.Table = table;

            // Triggering combat advances turnId to combat-action with actor & seat metadata.
            Assert.True(debug.Event("guards").Succeeded);
            PendingTurn tCombat = session.Wake.Observe(session);
            Assert.True(tCombat.TurnId > tPlay.TurnId);
            Assert.Equal("combat-action", tCombat.Kind);
            Assert.False(string.IsNullOrWhiteSpace(tCombat.Actor));
            Assert.Equal("Patch", tCombat.Seat);

            // SessionProjection and tales.state both expose pendingTurn.
            using (JsonDocument proj = JsonDocument.Parse(SessionProjection.Build(session).ToJsonString()))
            {
                Assert.Equal(tCombat.TurnId, proj.RootElement.GetProperty("pendingTurn").GetProperty("turnId").GetUInt64());
                Assert.Equal("combat-action", proj.RootElement.GetProperty("pendingTurn").GetProperty("kind").GetString());
            }

            DebugCommandResult state = debug.State();
            Assert.True(state.Succeeded);
            using (JsonDocument stateDoc = JsonDocument.Parse(state.Message))
            {
                Assert.Equal(tCombat.TurnId, stateDoc.RootElement.GetProperty("pendingTurn").GetProperty("turnId").GetUInt64());
            }

            // Disabling wake clears URL cleanly.
            Assert.True(debug.Wake("http://127.0.0.1:9999/wake").Succeeded);
            Assert.Equal("http://127.0.0.1:9999/wake", session.Wake.Url);
            Assert.True(debug.Wake("off").Succeeded);
            Assert.Null(session.Wake.Url);
            session.Wake.Dispose();
        });
    }

    [Fact]
    public async Task TurnWakeDeliversLoopbackHttpWakeThroughEngineHttpWithoutBlocking()
    {
        int port;
        using (TcpListener probe = new(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        List<(string Method, string? ContentType, string Body)> receivedPosts = [];
        using HttpListener listener = new();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        Task serverTask = Task.Run(() =>
        {
            while (listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = listener.GetContext();
                    using StreamReader reader = new(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8);
                    string requestBody = reader.ReadToEnd();
                    lock (receivedPosts)
                    {
                        receivedPosts.Add((ctx.Request.HttpMethod, ctx.Request.ContentType, requestBody));
                    }

                    byte[] body = Encoding.UTF8.GetBytes("{\"ok\":true}");
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = body.Length;
                    ctx.Response.OutputStream.Write(body, 0, body.Length);
                    ctx.Response.Close();
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        });

        try
        {
            using TempModules scratch = new();
            List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
                .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
                .ToList();

            using EngineTestHost host = EngineTestHost.Create();
            GameSession? session = null;
            TalesDebugModule? debug = null;
            PendingTurn? combatTurn = null;
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                session = new GameSession(library);
                debug = new TalesDebugModule(session, engine, () => { });

                Assert.True(debug.Wake($"http://127.0.0.1:{port}/wake").Succeeded);
                Assert.True(debug.Start("sample-crypt", "3").Succeeded);
                Assert.True(debug.Event("guards").Succeeded);
                combatTurn = session.Wake.Observe(session);
                session.Wake.Tick(engine);
            });

            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (session!.Wake.LastDeliveredTurnId < combatTurn!.TurnId && session.Wake.LastError is null && DateTime.UtcNow < deadline)
            {
                host.Call(engine => session.Wake.Tick(engine));
                await Task.Delay(15);
            }

            Assert.Null(session.Wake.LastError);
            Assert.Equal(combatTurn.TurnId, session.Wake.LastDeliveredTurnId);
            Assert.True(session.Wake.DeliveryCount >= 1);

            lock (receivedPosts)
            {
                Assert.Contains(receivedPosts, post =>
                {
                    if (!string.Equals(post.Method, "POST", StringComparison.OrdinalIgnoreCase)
                        || post.ContentType is null
                        || !post.ContentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    using JsonDocument doc = JsonDocument.Parse(post.Body);
                    JsonElement root = doc.RootElement;
                    return root.GetProperty("turnId").GetUInt64() == combatTurn.TurnId
                        && root.GetProperty("kind").GetString() == "combat-action"
                        && root.GetProperty("screen").GetString() == "combat";
                });
            }

            // Unreachable loopback receiver records LastError without throwing or stalling gameplay.
            listener.Stop();
            PendingTurn? nextTurn = null;
            host.Call(engine =>
            {
                Assert.True(debug!.Play("end").Succeeded);
                nextTurn = session.Wake.Observe(session);
                session.Wake.Tick(engine);
            });

            DateTime failDeadline = DateTime.UtcNow.AddSeconds(5);
            while (session.Wake.LastError is null && DateTime.UtcNow < failDeadline)
            {
                host.Call(engine => session.Wake.Tick(engine));
                await Task.Delay(15);
            }

            Assert.NotNull(session.Wake.LastError);
            Assert.True(nextTurn!.TurnId > combatTurn.TurnId);
            host.Call(_ => session.Wake.Dispose());
        }
        finally
        {
            if (listener.IsListening)
            {
                listener.Stop();
            }

            await serverTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }
}
