using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Game;
using RustyTales.Inference;

namespace RustyTales.Tests;

public sealed class LocalInferenceSidecarTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri? Uri, string? Body, string? Auth)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            Requests.Add((request.Method, request.RequestUri, body, request.Headers.Authorization?.ToString()));
            return await responder(request);
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static string CompletionJson(string content, double? logprob = -0.05)
    {
        string logprobsPart = logprob is double lp
            ? $$"""
                "logprobs": {
                  "content": [
                    { "token": {{JsonSerializer.Serialize(content)}}, "logprob": {{lp.ToString(System.Globalization.CultureInfo.InvariantCulture)}} }
                  ]
                }
                """
            : """
                "logprobs": null
                """;
        return $$"""
            {
              "id": "chatcmpl-test",
              "model": "sir",
              "choices": [
                {
                  "index": 0,
                  "message": { "role": "assistant", "content": {{JsonSerializer.Serialize(content)}} },
                  "finish_reason": "stop",
                  {{logprobsPart}}
                }
              ]
            }
            """;
    }

    [Fact]
    public void HelpersConfig_DefaultsDisabled_ValidatesAndRoundTrips()
    {
        HelpersConfig def = new();
        Assert.Equal(HelpersMode.Disabled, def.ParsedMode);
        Assert.False(def.Sir.Enabled);
        Assert.False(def.Osiris.Enabled);
        Assert.False(def.Porter.Enabled);
        Assert.Equal(0.85, def.Sir.AutoExecuteThreshold);
        Assert.Equal(0.50, def.Sir.ConfirmThreshold);
        Assert.Empty(def.Validate());

        string tempDir = Path.Combine(Path.GetTempPath(), $"tales-helpers-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string cfgPath = Path.Combine(tempDir, "helpers.json");
            Assert.Equal(HelpersMode.Disabled, HelpersConfigStore.Load(cfgPath).ParsedMode);

            HelpersConfig custom = new()
            {
                Mode = "remote",
                Sir = new HelpersRoleConfig { Enabled = true, Model = "sir-qwen", AutoExecuteThreshold = 0.88, ConfirmThreshold = 0.55 },
                Osiris = new HelpersRoleConfig { Enabled = true, Model = "osiris" },
                Porter = new HelpersRoleConfig { Enabled = false, Model = "porter-speedy" },
                Remote = new RemoteInferenceConfig { BaseUrl = "http://127.0.0.1:9191/v1", ApiKey = "env:TEST_KEY", TimeoutMs = 2500 },
            };
            HelpersConfigStore.Save(custom, cfgPath);

            HelpersConfig reloaded = HelpersConfigStore.Load(cfgPath);
            Assert.Equal(HelpersMode.Remote, reloaded.ParsedMode);
            Assert.True(reloaded.Sir.Enabled);
            Assert.Equal("sir-qwen", reloaded.Sir.Model);
            Assert.Equal(0.88, reloaded.Sir.AutoExecuteThreshold);
            Assert.Equal(0.55, reloaded.Sir.ConfirmThreshold);
            Assert.Equal("http://127.0.0.1:9191/v1", reloaded.Remote.BaseUrl);
            Assert.Equal("env:TEST_KEY", reloaded.Remote.ApiKey);

            // Invalid thresholds & URL are caught by Validate().
            HelpersConfig bad = custom.Clone();
            bad.Remote.BaseUrl = "ftp://not-http";
            bad.Sir.ConfirmThreshold = 0.95;
            bad.Sir.AutoExecuteThreshold = 0.80;
            List<string> errors = bad.Validate();
            Assert.Contains(errors, e => e.Contains("remote.base_url"));
            Assert.Contains(errors, e => e.Contains("confirm_threshold"));

            // Corrupt JSON on disk falls back safely to disabled without throwing.
            File.WriteAllText(cfgPath, "{ not valid json");
            string? warning = null;
            HelpersConfig fallback = HelpersConfigStore.Load(cfgPath, w => warning = w);
            Assert.Equal(HelpersMode.Disabled, fallback.ParsedMode);
            Assert.NotNull(warning);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SirRouter_EnforcesConfidenceThresholds_AndGracefulOfflineFallback()
    {
        double? nextLogprob = -0.05; // exp(-0.05) ~= 0.951 -> AutoExecute
        string nextReply = """{"kind":"command","cmds":["forward"]}""";
        bool failNetwork = false;

        using StubHttpHandler handler = new(req =>
        {
            if (failNetwork)
            {
                throw new HttpRequestException("connection refused");
            }

            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("""{ "data": [ { "id": "sir" } ] }"""));
            }

            return Task.FromResult(JsonResponse(CompletionJson(nextReply, nextLogprob)));
        });

        using LocalInferenceClient client = new("http://127.0.0.1:8080", apiKey: "secret-token", handler: handler);
        HelpersRoleConfig role = new() { Enabled = true, Model = "sir", AutoExecuteThreshold = 0.85, ConfirmThreshold = 0.50 };
        SirContext ctx = new("exploration", "Crypt", "(1,1) facing north", ["forward", "look", "search"], ["Guard"], ["north"], ["You enter the crypt."]);

        InferenceHealth health = await client.CheckHealthAsync();
        Assert.True(health.Healthy);
        Assert.Contains("sir", health.Models);

        // High confidence -> AutoExecute + verify deterministic OpenAI payload flags and trained prompt envelope.
        SirDecision high = await SpecialistRouter.RouteSirAsync(client, role, "walk ahead", ctx);
        Assert.Equal(SirOutcome.AutoExecute, high.Outcome);
        Assert.Equal("forward", high.CanonicalCommand);
        Assert.Equal(["forward"], high.Commands);
        Assert.True(high.Confidence >= 0.85);

        (HttpMethod _, Uri? uri, string? body, string? auth) = handler.Requests.Last();
        Assert.EndsWith("/v1/chat/completions", uri!.AbsolutePath);
        Assert.Equal("Bearer secret-token", auth);
        using (JsonDocument doc = JsonDocument.Parse(body!))
        {
            Assert.Equal(0.0, doc.RootElement.GetProperty("temperature").GetDouble());
            Assert.True(doc.RootElement.GetProperty("logprobs").GetBoolean());
            Assert.Equal(5, doc.RootElement.GetProperty("top_logprobs").GetInt32());
            Assert.False(doc.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("stop", out _));

            JsonElement msgs = doc.RootElement.GetProperty("messages");
            Assert.Equal(SpecialistRouter.SirSystemPrompt, msgs[0].GetProperty("content").GetString());
            string userMsg = msgs[1].GetProperty("content").GetString()!;
            Assert.Contains("[ROOM STATE]", userMsg);
            Assert.Contains("[/ROOM STATE]", userMsg);
            Assert.Contains("[INPUT]\nwalk ahead\n[/INPUT]", userMsg);
        }

        // Multi-command (1-3 commands) + <think> and markdown fence stripping.
        nextReply = "<think>step north then grab key</think>\n```json\n{\"kind\":\"command\",\"cmds\":[\"north\",\"take key\"]}\n```";
        nextLogprob = -0.04;
        SirDecision multi = await SpecialistRouter.RouteSirAsync(client, role, "grab the key north of me", ctx);
        Assert.Equal(SirOutcome.AutoExecute, multi.Outcome);
        Assert.Equal("north", multi.CanonicalCommand);
        Assert.Equal(["north", "take key"], multi.Commands);

        // Medium confidence (~0.70) -> Confirm.
        nextReply = """{"kind":"command","cmds":["search"]}""";
        nextLogprob = -0.35;
        SirDecision med = await SpecialistRouter.RouteSirAsync(client, role, "check the stones", ctx);
        Assert.Equal(SirOutcome.Confirm, med.Outcome);
        Assert.Equal("search", med.CanonicalCommand);
        Assert.Equal(["search"], med.Commands);
        Assert.InRange(med.Confidence, 0.50, 0.849);

        // Clarify outcome.
        nextReply = """{"kind":"clarify","msg":"Which stone do you want to search?"}""";
        nextLogprob = -0.05;
        SirDecision clarify = await SpecialistRouter.RouteSirAsync(client, role, "touch the stone", ctx);
        Assert.Equal(SirOutcome.Clarify, clarify.Outcome);
        Assert.Null(clarify.CanonicalCommand);
        Assert.Equal("Which stone do you want to search?", clarify.ClarificationMessage);

        // UnmappedIntent outcome.
        nextReply = """{"kind":"unmapped_intent","verb":"kick","item":null,"target":"iron_door","reason":"no kick verb"}""";
        nextLogprob = -0.05;
        SirDecision unmapped = await SpecialistRouter.RouteSirAsync(client, role, "kick the iron door", ctx);
        Assert.Equal(SirOutcome.UnmappedIntent, unmapped.Outcome);
        Assert.Null(unmapped.CanonicalCommand);
        Assert.NotNull(unmapped.UnmappedIntent);
        Assert.Equal("kick", unmapped.UnmappedIntent!.Verb);
        Assert.Null(unmapped.UnmappedIntent.Item);
        Assert.Equal("iron_door", unmapped.UnmappedIntent.Target);
        Assert.Equal("no kick verb", unmapped.UnmappedIntent.Reason);

        // Safety guards: no-op rewrite, yes/no polarity flip, bare vertical->cardinal guess.
        nextReply = """{"kind":"command","cmds":["look"]}""";
        nextLogprob = -0.02;
        SirDecision noop = await SpecialistRouter.RouteSirAsync(client, role, "look", ctx);
        Assert.Equal(SirOutcome.None, noop.Outcome);
        Assert.Equal("noop_rewrite", noop.Error);

        nextReply = """{"kind":"command","cmds":["ask yes"]}""";
        SirDecision flipNo = await SpecialistRouter.RouteSirAsync(client, role, "choose no", ctx);
        Assert.Equal(SirOutcome.None, flipNo.Outcome);
        Assert.Equal("polarity_flip_no_to_yes", flipNo.Error);

        nextReply = """{"kind":"command","cmds":["no"]}""";
        SirDecision flipYes = await SpecialistRouter.RouteSirAsync(client, role, "yes", ctx);
        Assert.Equal(SirOutcome.None, flipYes.Outcome);
        Assert.Equal("polarity_flip_yes_to_no", flipYes.Error);

        nextReply = """{"kind":"command","cmds":["south"]}""";
        SirDecision vertical = await SpecialistRouter.RouteSirAsync(client, role, "down", ctx);
        Assert.Equal(SirOutcome.None, vertical.Outcome);
        Assert.Equal("vertical_cardinal_guess", vertical.Error);

        // Destructive/area-transition guard: block `tick 1 -> next-call`, allow explicit transition requests.
        nextReply = """{"kind":"command","cmds":["next-call"]}""";
        SirDecision badTransition = await SpecialistRouter.RouteSirAsync(client, role, "tick 1", ctx);
        Assert.Equal(SirOutcome.None, badTransition.Outcome);
        Assert.Equal("unsafe_transition_rewrite", badTransition.Error);

        SirDecision explicitTransition = await SpecialistRouter.RouteSirAsync(client, role, "start next call", ctx);
        Assert.Equal(SirOutcome.AutoExecute, explicitTransition.Outcome);
        Assert.Equal("next-call", explicitTransition.CanonicalCommand);

        // Low confidence (~0.30) -> None.
        nextReply = """{"kind":"command","cmds":["look"]}""";
        nextLogprob = -1.20;
        SirDecision low = await SpecialistRouter.RouteSirAsync(client, role, "gibberish", ctx);
        Assert.Equal(SirOutcome.None, low.Outcome);
        Assert.Null(low.CanonicalCommand);

        // Non-JSON / malformed / unknown kind -> None even at high confidence.
        nextReply = "NONE";
        nextLogprob = -0.01;
        SirDecision noneReply = await SpecialistRouter.RouteSirAsync(client, role, "sing opera", ctx);
        Assert.Equal(SirOutcome.None, noneReply.Outcome);

        nextReply = """{"kind":"teleport","cmds":["north"]}""";
        SirDecision unknownKind = await SpecialistRouter.RouteSirAsync(client, role, "blink north", ctx);
        Assert.Equal(SirOutcome.None, unknownKind.Outcome);

        // Missing logprobs -> never silently auto-executes.
        nextReply = """{"kind":"command","cmds":["forward"]}""";
        nextLogprob = null;
        SirDecision noLogprobs = await SpecialistRouter.RouteSirAsync(client, role, "go forward", ctx);
        Assert.Equal(SirOutcome.None, noLogprobs.Outcome);

        // Network offline -> graceful non-throwing fallback.
        failNetwork = true;
        SirDecision offline = await SpecialistRouter.RouteSirAsync(client, role, "walk ahead", ctx);
        Assert.Equal(SirOutcome.None, offline.Outcome);
        Assert.NotNull(offline.Error);
    }

    [Fact]
    public async Task OsirisAndPorter_EnforceClosedVocabulary_AndRejectHallucinations()
    {
        string nextReply = "EXTINGUISH";
        using StubHttpHandler handler = new(_ => Task.FromResult(JsonResponse(CompletionJson(nextReply, -0.04))));
        using LocalInferenceClient client = new("http://127.0.0.1:8080/v1", handler: handler);

        HelpersRoleConfig osirisRole = new() { Enabled = true, Model = "osiris", ConfirmThreshold = 0.50 };
        OsirisRequest osirisReq = new("pour", "water", "torch", ["extinguish", "ignite", "wet"]);
        OsirisDecision validOsiris = await SpecialistRouter.ResolveOsirisAsync(client, osirisRole, osirisReq);
        Assert.True(validOsiris.Matched);
        Assert.Equal("extinguish", validOsiris.Outcome);

        nextReply = "summon_dragon";
        OsirisDecision hallucinatedOsiris = await SpecialistRouter.ResolveOsirisAsync(client, osirisRole, osirisReq);
        Assert.False(hallucinatedOsiris.Matched);
        Assert.Null(hallucinatedOsiris.Outcome);
        Assert.Contains("closed vocabulary", hallucinatedOsiris.Error);

        HelpersRoleConfig porterRole = new() { Enabled = true, Model = "porter-speedy", ConfirmThreshold = 0.50 };
        PorterRequest porterReq = new("Fighter", "Goblin at (2,1)", ["attack goblin", "guard", "end"]);
        nextReply = "attack goblin";
        PorterDecision validPorter = await SpecialistRouter.SuggestPorterAsync(client, porterRole, porterReq);
        Assert.True(validPorter.HasSuggestion);
        Assert.Equal("attack goblin", validPorter.Action);

        nextReply = "teleport away";
        PorterDecision hallucinatedPorter = await SpecialistRouter.SuggestPorterAsync(client, porterRole, porterReq);
        Assert.False(hallucinatedPorter.HasSuggestion);
        Assert.Null(hallucinatedPorter.Action);
    }

    [Fact]
    public async Task LlamaServerSidecar_SpawnsLoopbackServer_ServesSir_AndTerminatesCleanly()
    {
        // Verify exact CLI args for real llama-server.
        BundledSidecarConfig argConfig = new()
        {
            ModelsPresetPath = null,
            ContextSize = 4096,
            FlashAttention = true,
            Reasoning = "off",
            ExtraArgs = ["--threads", "2"],
        };
        List<string> args = LlamaServerSidecar.BuildArguments(argConfig, 12345, "/tmp/tales-omni.gguf");
        Assert.Equal(["--host", "127.0.0.1", "--port", "12345", "--model", Path.GetFullPath("/tmp/tales-omni.gguf"), "--ctx-size", "4096", "--flash-attn", "on", "--reasoning", "off", "--threads", "2"], args);

        // Spawn a real loopback mock OpenAI server child process via python3 wrapper script so we verify
        // ephemeral 127.0.0.1 port allocation, /v1/models readiness polling, completion round-trip,
        // and clean process-tree shutdown with zero orphan left behind.
        string tempDir = Path.Combine(Path.GetTempPath(), $"tales-sidecar-proc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeServerPath = Path.Combine(tempDir, "mock-llama-server.sh");
            string pyScriptPath = Path.Combine(tempDir, "mock_server.py");
            File.WriteAllText(pyScriptPath, """
                import json, sys
                from http.server import BaseHTTPRequestHandler, HTTPServer

                host = "127.0.0.1"
                port = 0
                args = sys.argv[1:]
                for i, a in enumerate(args):
                    if a == "--host" and i + 1 < len(args):
                        host = args[i + 1]
                    elif a == "--port" and i + 1 < len(args):
                        port = int(args[i + 1])

                class Handler(BaseHTTPRequestHandler):
                    def log_message(self, fmt, *a):
                        pass
                    def do_GET(self):
                        if self.path == "/v1/models":
                            body = json.dumps({"data": [{"id": "sir"}]}).encode()
                            self.send_response(200)
                            self.send_header("Content-Type", "application/json")
                            self.send_header("Content-Length", str(len(body)))
                            self.end_headers()
                            self.wfile.write(body)
                        else:
                            self.send_response(404)
                            self.end_headers()
                    def do_POST(self):
                        length = int(self.headers.get("Content-Length", "0"))
                        _ = self.rfile.read(length)
                        body = json.dumps({
                            "id": "mock-1",
                            "model": "sir",
                            "choices": [{
                                "index": 0,
                                "message": {"role": "assistant", "content": "{\"kind\":\"command\",\"cmds\":[\"forward\"]}"},
                                "finish_reason": "stop",
                                "logprobs": {"content": [{"token": "forward", "logprob": -0.02}]}
                            }]
                        }).encode()
                        self.send_response(200)
                        self.send_header("Content-Type", "application/json")
                        self.send_header("Content-Length", str(len(body)))
                        self.end_headers()
                        self.wfile.write(body)

                HTTPServer((host, port), Handler).serve_forever()
                """);

            File.WriteAllText(fakeServerPath, $"#!/usr/bin/env bash\nexec python3 \"{pyScriptPath}\" \"$@\"\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    fakeServerPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            string dummyModel = Path.Combine(tempDir, "dummy.gguf");
            File.WriteAllText(dummyModel, "GGUF");

            HelpersConfig config = new()
            {
                Mode = "bundled",
                Sir = new HelpersRoleConfig { Enabled = true, Model = "sir" },
                Bundled = new BundledSidecarConfig
                {
                    BinaryPath = fakeServerPath,
                    ModelPath = dummyModel,
                    StartupTimeoutMs = 10_000,
                },
            };

            int pid;
            using (HelpersHost host = new(config))
            {
                SirContext ctx = new("exploration", "Crypt", "(1,1) facing north", ["forward", "look"], [], ["north"], []);
                SirDecision decision = await host.RouteSirAsync("stroll north", ctx);
                Assert.Equal(SirOutcome.AutoExecute, decision.Outcome);
                Assert.Equal("forward", decision.CanonicalCommand);
                Assert.True(host.IsSidecarRunning);
                Assert.StartsWith("http://127.0.0.1:", host.ActiveBaseUrl);

                HelpersStatus status = await host.GetStatusAsync(probeHealth: true);
                Assert.True(status.Healthy);
                Assert.True(status.SidecarRunning);
                Assert.NotNull(status.SidecarPid);
                pid = status.SidecarPid!.Value;
            }

            // After Dispose, the sidecar child process must not remain alive.
            bool stillRunning = false;
            try
            {
                using Process proc = Process.GetProcessById(pid);
                stillRunning = !proc.WaitForExit(2000);
            }
            catch (ArgumentException)
            {
                stillRunning = false;
            }

            Assert.False(stillRunning, $"Expected sidecar process {pid} to terminate cleanly on Dispose.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SidecarInstaller_VerifiesSha256_AndRejectsMismatch()
    {
        byte[] payload = Encoding.UTF8.GetBytes("fake-gguf-model-bytes");
        string expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        using StubHttpHandler handler = new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload),
        }));
        using HttpClient http = new(handler, disposeHandler: false);

        string tempDir = Path.Combine(Path.GetTempPath(), $"tales-install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string dest = Path.Combine(tempDir, "models", "tales-omni.gguf");
            SidecarInstallResult bad = await SidecarInstaller.DownloadVerifiedAsync(
                "https://example.invalid/tales-omni.gguf",
                dest,
                expectedSha256: new string('0', 64),
                http: http);
            Assert.False(bad.Ok);
            Assert.Contains("SHA-256 mismatch", bad.Error);
            Assert.False(File.Exists(dest));

            SidecarInstallResult good = await SidecarInstaller.DownloadVerifiedAsync(
                "https://example.invalid/tales-omni.gguf",
                dest,
                expectedSha256: expectedSha,
                http: http);
            Assert.True(good.Ok);
            Assert.False(good.AlreadyPresent);
            Assert.Equal(expectedSha, good.Sha256);
            Assert.True(File.Exists(dest));

            // Second call with matching SHA-256 short-circuits cleanly.
            SidecarInstallResult cached = await SidecarInstaller.DownloadVerifiedAsync(
                "https://example.invalid/tales-omni.gguf",
                dest,
                expectedSha256: expectedSha,
                http: http);
            Assert.True(cached.Ok);
            Assert.True(cached.AlreadyPresent);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void GameSession_SirFallback_RecordsCanonicalCommand_ConfirmFlow_AndOfflineParity()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "test-art", "test-crypt" }
            .Select(id => EngineContentTests.Pack(Rules.TestModulePath(id), scratch))
            .ToList();

        string nextReply = """{"kind":"command","cmds":["forward"]}""";
        double nextLogprob = -0.04;
        using StubHttpHandler handler = new(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("""{ "data": [ { "id": "sir" } ] }"""));
            }

            return Task.FromResult(JsonResponse(CompletionJson(nextReply, nextLogprob)));
        });

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            try
            {
                // Start with helpers explicitly disabled -> parser miss refuses with zero HTTP requests.
                session.ReplaceHelpers(new HelpersHost(new HelpersConfig { Mode = "disabled" }, testHandler: handler));
                TalesDebugModule debug = new(session, engine, () => { });
                var startRes = debug.Start("test-crypt", "42");
                Assert.True(startRes.Succeeded, startRes.Message);

                int yStart = session.Runner!.State.Y;
                using (JsonDocument cmd = JsonDocument.Parse("""{ "action": "play", "command": "stroll onward" }"""))
                {
                    GameCommands.Run(session, engine, cmd.RootElement, "console");
                }

                Assert.NotNull(session.LastRefusal);
                Assert.Equal(yStart, session.Runner.State.Y);
                Assert.Empty(handler.Requests);

                // Enable remote Sir -> high-confidence auto-exec routes "stroll onward" to "forward",
                // restores Commands counter for deterministic dice parity, and records "forward" in SessionRecorder.
                HelpersConfig enabled = new()
                {
                    Mode = "remote",
                    Sir = new HelpersRoleConfig { Enabled = true, Model = "sir", AutoExecuteThreshold = 0.85, ConfirmThreshold = 0.50 },
                    Remote = new RemoteInferenceConfig { BaseUrl = "http://127.0.0.1:8080/v1" },
                };
                session.ReplaceHelpers(new HelpersHost(enabled, testHandler: handler));

                int commandsBefore = session.Runner.State.Commands;
                using (JsonDocument cmd = JsonDocument.Parse("""{ "action": "play", "command": "stroll onward" }"""))
                {
                    GameCommands.Run(session, engine, cmd.RootElement, "console");
                }

                Assert.Null(session.LastRefusal);
                Assert.NotEqual(yStart, session.Runner.State.Y);
                Assert.Equal(commandsBefore + 1, session.Runner.State.Commands);

                // SessionRecorder must record canonical "forward", NOT "stroll onward"!
                RecordedCommand lastRecorded = session.Recorder.Entries.Last();
                Assert.Equal(["forward"], lastRecorded.ScriptLines);

                // Medium confidence -> queues PendingSirSuggestion; "confirm" executes and records canonical "look".
                nextReply = """{"kind":"command","cmds":["look"]}""";
                nextLogprob = -0.35;
                using (JsonDocument cmd = JsonDocument.Parse("""{ "action": "play", "command": "peer around room" }"""))
                {
                    GameCommands.Run(session, engine, cmd.RootElement, "console");
                }

                Assert.Equal("look", session.PendingSirSuggestion);
                JsonObject proj = SessionProjection.Build(session);
                Assert.Equal("look", proj["helpers"]!["pendingSuggestion"]!.GetValue<string>());

                using (JsonDocument confirmCmd = JsonDocument.Parse("""{ "action": "play", "command": "confirm" }"""))
                {
                    GameCommands.Run(session, engine, confirmCmd.RootElement, "console");
                }

                Assert.Null(session.PendingSirSuggestion);
                Assert.Null(session.LastRefusal);
                Assert.Equal(["look"], session.Recorder.Entries.Last().ScriptLines);

                // Clarify reply -> posts Sir note and does not queue a suggestion or accept the parser miss.
                nextReply = """{"kind":"clarify","msg":"Which lever do you mean?"}""";
                nextLogprob = -0.04;
                using (JsonDocument clarifyCmd = JsonDocument.Parse("""{ "action": "play", "command": "yank the lever" }"""))
                {
                    GameCommands.Run(session, engine, clarifyCmd.RootElement, "console");
                }

                Assert.Null(session.PendingSirSuggestion);
                Assert.Contains(session.Notes, n => n.Contains("Which lever do you mean?"));
                Assert.NotNull(session.LastRefusal);

                // In-game console `helpers status` & `helpers disable` parity.
                Assert.True(ConsoleCommands.TryTranslate(session, "helpers status", out JsonObject? statusPayload, out string? statusNotice));
                Assert.Null(statusPayload);
                Assert.Contains("Helpers: remote", statusNotice);

                Assert.True(ConsoleCommands.TryTranslate(session, "helpers disable", out JsonObject? disablePayload, out _));
                Assert.Equal("helpers-config", disablePayload!["action"]!.GetValue<string>());
                Assert.Equal("disabled", disablePayload["mode"]!.GetValue<string>());
            }
            finally
            {
                session.DisposeHelpers();
            }
        });
    }

    [Fact]
    public async Task CliHelpers_ConfigAndPlayWithRemoteSir_EndToEnd()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"tales-cli-helpers-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        // Bind an ephemeral loopback port atomically with TcpListener (no probe-then-rebind race
        // with HttpListener that can intermittently fail with Address already in use on busy hosts).
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using CancellationTokenSource cts = new();
        Task serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cts.Token);
                }
                catch
                {
                    break;
                }

                using (client)
                using (NetworkStream stream = client.GetStream())
                {
                    byte[] reqBuf = new byte[8192];
                    int read = 0;
                    try
                    {
                        read = await stream.ReadAsync(reqBuf, cts.Token);
                    }
                    catch
                    {
                        continue;
                    }

                    string reqText = Encoding.UTF8.GetString(reqBuf, 0, read);
                    string firstLine = reqText.Split("\r\n", 2, StringSplitOptions.None)[0];
                    string path = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 2 } parts
                        ? parts[1]
                        : "/";
                    string body = path.EndsWith("/models", StringComparison.Ordinal)
                        ? """{ "data": [ { "id": "sir" } ] }"""
                        : CompletionJson("""{"kind":"command","cmds":["forward"]}""", -0.03);
                    byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                    string header = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                    byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                    try
                    {
                        await stream.WriteAsync(headerBytes, cts.Token);
                        await stream.WriteAsync(bodyBytes, cts.Token);
                        await stream.FlushAsync(cts.Token);
                    }
                    catch
                    {
                        // Client disconnected.
                    }
                }
            }
        });

        try
        {
            string cfgPath = Path.Combine(tempDir, "helpers.json");
            StringWriter sw = new();
            int exit = TalesCli.Run(["helpers", "status", "--config", cfgPath, "--json"], sw, Rules.RepositoryRoot);
            Assert.Equal(TalesCli.Ok, exit);
            using (JsonDocument doc = JsonDocument.Parse(sw.ToString()))
            {
                Assert.Equal("disabled", doc.RootElement.GetProperty("mode").GetString());
            }

            sw = new StringWriter();
            exit = TalesCli.Run(["helpers", "enable", "remote", "--url", $"http://127.0.0.1:{port}/v1", "--sir", "--config", cfgPath, "--json"], sw, Rules.RepositoryRoot);
            Assert.Equal(TalesCli.Ok, exit);

            sw = new StringWriter();
            exit = TalesCli.Run(["helpers", "test", "--role", "sir", "--input", "head north", "--config", cfgPath, "--json"], sw, Rules.RepositoryRoot);
            Assert.Equal(TalesCli.Ok, exit);
            using (JsonDocument doc = JsonDocument.Parse(sw.ToString()))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("autoexecute", doc.RootElement.GetProperty("outcome").GetString());
                Assert.Equal("forward", doc.RootElement.GetProperty("command").GetString());
                Assert.Equal("forward", doc.RootElement.GetProperty("commands")[0].GetString());
            }

            // `tales play` with --helpers remote routes parser miss "stroll ahead" -> "forward" cleanly.
            string partyPath = Path.Combine(tempDir, "ada.json");
            sw = new StringWriter();
            exit = TalesCli.Run(
                ["character", "make", "--module", "modules/classic", "--class", "fighter", "--race", "human", "--name", "Ada", "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--seed", "2", "--out", partyPath],
                sw,
                Rules.RepositoryRoot);
            Assert.Equal(TalesCli.Ok, exit);

            string scriptPath = Path.Combine(tempDir, "script.txt");
            File.WriteAllText(scriptPath, "stroll ahead\nstatus\n");

            sw = new StringWriter();
            exit = TalesCli.Run(
                ["play", "--campaign", Path.Combine(Rules.FixturesRoot, "test-crypt"), "--party", partyPath, "--seed", "42", "--script", scriptPath, "--helpers", "remote", "--helpers-url", $"http://127.0.0.1:{port}/v1", "--fail-on-refusal"],
                sw,
                Rules.RepositoryRoot);
            Assert.Equal(TalesCli.Ok, exit);
            Assert.Contains("> forward", sw.ToString());

            // Without --helpers, the same script deterministically refuses (zero network call).
            sw = new StringWriter();
            exit = TalesCli.Run(
                ["play", "--campaign", Path.Combine(Rules.FixturesRoot, "test-crypt"), "--party", partyPath, "--seed", "42", "--script", scriptPath, "--fail-on-refusal"],
                sw,
                Rules.RepositoryRoot);
            Assert.Equal(TalesCli.Invalid, exit);

            sw = new StringWriter();
            exit = TalesCli.Run(["helpers", "disable", "--config", cfgPath, "--json"], sw, Rules.RepositoryRoot);
            Assert.Equal(TalesCli.Ok, exit);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await serverTask;
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
