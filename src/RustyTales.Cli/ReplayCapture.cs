using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RustyTales.Cli;

/// <summary>
/// Captures PNG screenshots of a running <c>RustyTales.Game</c> streamed browser
/// page over headless Chromium's Chrome DevTools Protocol (CDP), using pure .NET
/// <see cref="ClientWebSocket"/> with zero external packages.
/// </summary>
internal sealed class ReplayBrowserCapture : IDisposable
{
    private readonly Process _process;
    private readonly string _profileDir;
    private readonly ClientWebSocket _socket;
    private int _nextId;
    private bool _disposed;

    private ReplayBrowserCapture(Process process, string profileDir, ClientWebSocket socket)
    {
        _process = process;
        _profileDir = profileDir;
        _socket = socket;
    }

    public static string? FindChromium()
    {
        if (Environment.GetEnvironmentVariable("TALES_CHROMIUM") is string env && !string.IsNullOrWhiteSpace(env))
        {
            string expanded = Path.GetFullPath(env.Trim());
            if (File.Exists(expanded))
            {
                return expanded;
            }
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] directCandidates =
        [
            Path.Combine(home, ".local", "bin", "chromium"),
            Path.Combine(home, ".local", "bin", "google-chrome"),
            "/usr/bin/chromium",
            "/usr/bin/chromium-browser",
            "/usr/bin/google-chrome",
        ];
        foreach (string candidate in directCandidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        string[] names = OperatingSystem.IsWindows()
            ? ["chrome.exe", "msedge.exe", "chromium.exe"]
            : ["chromium", "chromium-browser", "google-chrome", "chrome"];
        foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string name in names)
            {
                string full = Path.Combine(dir, name);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        return null;
    }

    public static (ReplayBrowserCapture? Capture, string? Error) Start(int width, int height)
    {
        string? chromium = FindChromium();
        if (chromium is null)
        {
            return (null, "Could not locate Chromium/Chrome for screenshot capture. Install chromium or set $TALES_CHROMIUM.");
        }

        int port = ReserveLoopbackPort();
        string profileDir = Path.Combine(Path.GetTempPath(), $"tales-replay-cdp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(profileDir);

        ProcessStartInfo psi = new(chromium)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        string[] flags =
        [
            "--headless=new",
            "--no-sandbox",
            "--disable-gpu-sandbox",
            "--disable-dev-shm-usage",
            "--enable-webgl",
            "--ignore-gpu-blocklist",
            "--hide-scrollbars",
            "--mute-audio",
            "--autoplay-policy=no-user-gesture-required",
            $"--window-size={width.ToString(CultureInfo.InvariantCulture)},{height.ToString(CultureInfo.InvariantCulture)}",
            $"--remote-debugging-port={port.ToString(CultureInfo.InvariantCulture)}",
            $"--user-data-dir={profileDir}",
            "about:blank",
        ];
        foreach (string flag in flags)
        {
            psi.ArgumentList.Add(flag);
        }

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null)
            {
                TryDeleteDirectory(profileDir);
                return (null, $"Failed to start Chromium at {chromium}.");
            }

            // Drain stderr asynchronously so Chromium never blocks on pipe buffers.
            StringBuilder stderrBuf = new();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null && stderrBuf.Length < 4096)
                {
                    stderrBuf.AppendLine(e.Data);
                }
            };
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();

            string? wsUrl = WaitForPageWebSocket(port, proc, timeoutMs: 15_000);
            if (wsUrl is null)
            {
                KillProcess(proc);
                TryDeleteDirectory(profileDir);
                string errTail = stderrBuf.ToString().Trim();
                return (null, $"Headless Chromium did not open a CDP page target on port {port}.{(errTail.Length > 0 ? $" ({errTail})" : "")}");
            }

            ClientWebSocket socket = new();
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
            socket.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();

            ReplayBrowserCapture capture = new(proc, profileDir, socket);
            capture.SendCommand("Emulation.setDeviceMetricsOverride", new JsonObject
            {
                ["width"] = width,
                ["height"] = height,
                ["deviceScaleFactor"] = 1,
                ["mobile"] = false,
            });
            return (capture, null);
        }
        catch (Exception ex)
        {
            if (proc is not null)
            {
                KillProcess(proc);
            }

            TryDeleteDirectory(profileDir);
            return (null, $"Failed to initialize headless Chromium capture: {ex.Message}");
        }
    }

    public string? NavigateAndWaitReady(string url, int timeoutMs = 20_000)
    {
        try
        {
            SendCommand("Page.enable", new JsonObject());
            SendCommand("Page.navigate", new JsonObject { ["url"] = url });

            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                JsonNode? eval = SendCommand("Runtime.evaluate", new JsonObject
                {
                    ["expression"] = """
                        (() => {
                          if (document.readyState !== 'complete') return 'loading';
                          const textLen = (document.body?.innerText || '').trim().length;
                          if (textLen === 0) return 'waiting';
                          const videos = Array.from(document.querySelectorAll('video'));
                          if (videos.length > 0) {
                            const playing = videos.some(v => v.readyState >= 2 && v.videoWidth > 0 && v.currentTime > 0);
                            return playing ? 'ready' : 'stream';
                          }
                          const canvas = document.querySelector('canvas');
                          if (canvas && canvas.width > 0 && canvas.height > 0) {
                            return 'ready';
                          }
                          return textLen > 20 ? 'dom' : 'waiting';
                        })()
                        """,
                    ["returnByValue"] = true,
                });
                string? status = eval?["result"]?["value"]?.GetValue<string>();
                if (status == "ready")
                {
                    // Allow one extra beat for the streamed video keyframe and DOM projection to settle.
                    Thread.Sleep(700);
                    return null;
                }

                Thread.Sleep(150);
            }

            // Even if video stream wasn't detected as ready, give a brief settle so DOM/canvas captures.
            Thread.Sleep(400);
            return null;
        }
        catch (Exception ex)
        {
            return $"Failed to open {url} in headless Chromium: {ex.Message}";
        }
    }

    public string? CapturePng(string outputPath)
    {
        try
        {
            JsonNode? result = SendCommand("Page.captureScreenshot", new JsonObject
            {
                ["format"] = "png",
                ["fromSurface"] = true,
            });
            string? b64 = result?["data"]?.GetValue<string>();
            if (string.IsNullOrEmpty(b64))
            {
                return "CDP Page.captureScreenshot returned empty image data.";
            }

            byte[] pngBytes = Convert.FromBase64String(b64);
            if (Path.GetDirectoryName(outputPath) is string dir && dir.Length > 0)
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(outputPath, pngBytes);
            return null;
        }
        catch (Exception ex)
        {
            return $"Failed to capture screenshot '{outputPath}': {ex.Message}";
        }
    }

    private JsonNode? SendCommand(string method, JsonObject parameters, int timeoutMs = 15_000)
    {
        int id = Interlocked.Increment(ref _nextId);
        JsonObject req = new()
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        };
        byte[] payload = Encoding.UTF8.GetBytes(req.ToJsonString());

        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(timeoutMs));
        _socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, cts.Token).GetAwaiter().GetResult();

        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            using MemoryStream ms = new();
            WebSocketReceiveResult recv;
            do
            {
                recv = _socket.ReceiveAsync(buffer, cts.Token).GetAwaiter().GetResult();
                if (recv.MessageType == WebSocketMessageType.Close)
                {
                    throw new IOException("CDP WebSocket closed unexpectedly.");
                }

                ms.Write(buffer, 0, recv.Count);
            }
            while (!recv.EndOfMessage);

            if (recv.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            JsonNode? node = JsonNode.Parse(ms.ToArray());
            if (node is not JsonObject obj)
            {
                continue;
            }

            if (obj["id"] is JsonValue idVal && idVal.TryGetValue(out int replyId) && replyId == id)
            {
                if (obj["error"] is JsonObject errObj)
                {
                    throw new InvalidOperationException($"CDP {method} failed: {errObj["message"]?.GetValue<string>() ?? errObj.ToJsonString()}");
                }

                return obj["result"];
            }
        }
    }

    private static string? WaitForPageWebSocket(int port, Process proc, int timeoutMs)
    {
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(2) };
        string listUrl = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/json/list";
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (proc.HasExited)
            {
                return null;
            }

            try
            {
                string json = http.GetStringAsync(listUrl).GetAwaiter().GetResult();
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        string type = item.TryGetProperty("type", out JsonElement t) ? t.GetString() ?? "" : "";
                        if (type == "page" && item.TryGetProperty("webSocketDebuggerUrl", out JsonElement ws) && ws.GetString() is string wsUrl)
                        {
                            return wsUrl;
                        }
                    }
                }
            }
            catch
            {
                // Chromium is still starting its debugging socket.
            }

            Thread.Sleep(100);
        }

        return null;
    }

    private static int ReserveLoopbackPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(2));
                _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token).GetAwaiter().GetResult();
            }
        }
        catch
        {
        }

        _socket.Dispose();
        KillProcess(_process);
        _process.Dispose();
        TryDeleteDirectory(_profileDir);
    }

    private static void KillProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}

/// <summary>Stitches captured PNG frames into a browser-compatible H.264 MP4 clip using <c>ffmpeg</c>.</summary>
internal static class ReplayMovieEncoder
{
    public static string? FindFfmpeg()
    {
        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        string exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string full = Path.Combine(dir, exe);
            if (File.Exists(full))
            {
                return full;
            }
        }

        return File.Exists("/usr/bin/ffmpeg") ? "/usr/bin/ffmpeg" : null;
    }

    public static string? EncodeMp4(IReadOnlyList<string> framePaths, string outputPath, double fps)
    {
        if (framePaths.Count == 0)
        {
            return "No frames were captured to encode into a movie.";
        }

        string? ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
        {
            return "Could not find `ffmpeg` on PATH to encode --movie output.";
        }

        double clampedFps = Math.Clamp(fps, 0.25, 60.0);
        double durationSec = 1.0 / clampedFps;
        string listFile = Path.Combine(Path.GetTempPath(), $"tales-replay-ffconcat-{Guid.NewGuid():N}.txt");
        try
        {
            StringBuilder sb = new();
            foreach (string frame in framePaths)
            {
                string escaped = Path.GetFullPath(frame).Replace("'", "'\\''", StringComparison.Ordinal);
                sb.Append("file '").Append(escaped).AppendLine("'");
                sb.Append("duration ").AppendLine(durationSec.ToString("0.######", CultureInfo.InvariantCulture));
            }

            // ffmpeg concat demuxer requires repeating the final frame without a trailing duration.
            string lastEscaped = Path.GetFullPath(framePaths[^1]).Replace("'", "'\\''", StringComparison.Ordinal);
            sb.Append("file '").Append(lastEscaped).AppendLine("'");
            File.WriteAllText(listFile, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (Path.GetDirectoryName(outputPath) is string outDir && outDir.Length > 0)
            {
                Directory.CreateDirectory(outDir);
            }

            double outFps = Math.Max(10.0, clampedFps);
            ProcessStartInfo psi = new(ffmpeg)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            string[] args =
            [
                "-loglevel", "error",
                "-y",
                "-f", "concat",
                "-safe", "0",
                "-i", listFile,
                "-vf", $"fps={outFps.ToString("0.##", CultureInfo.InvariantCulture)},scale=trunc(iw/2)*2:trunc(ih/2)*2,format=yuv420p",
                "-c:v", "libx264",
                "-crf", "18",
                "-movflags", "+faststart",
                outputPath,
            ];
            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(180_000);
            if (proc.ExitCode != 0)
            {
                return $"ffmpeg exited {proc.ExitCode}: {stderr.Trim()}";
            }

            return null;
        }
        catch (Exception ex)
        {
            return $"Failed to encode movie '{outputPath}': {ex.Message}";
        }
        finally
        {
            try
            {
                if (File.Exists(listFile))
                {
                    File.Delete(listFile);
                }
            }
            catch
            {
            }
        }
    }
}
