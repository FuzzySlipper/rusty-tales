using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace RustyTales.Inference;

/// <summary>Result of attempting to start or verify the managed loopback <c>llama-server</c> sidecar.</summary>
public sealed record SidecarStartResult(
    bool Ready,
    string? BaseUrl,
    int? Port,
    int? ProcessId,
    IReadOnlyList<string> Models,
    string? Error = null);

/// <summary>
/// Manages an optional local loopback <c>llama-server</c> child process for <see cref="HelpersMode.Bundled"/>.
/// Strictly binds <c>127.0.0.1:&lt;ephemeral_port&gt;</c>, polls <c>/v1/models</c>, restarts with bounded
/// backoff on crash, and guarantees process-tree cleanup on stop, dispose, or host exit.
/// </summary>
public sealed class LlamaServerSidecar : IDisposable
{
    private readonly BundledSidecarConfig _config;
    private readonly string _resolvedBinary;
    private readonly string? _resolvedModelPath;
    private readonly object _gate = new();
    private readonly Queue<string> _recentOutput = new();
    private readonly EventHandler _processExitHandler;

    private Process? _process;
    private int _port;
    private int _restartCount;
    private bool _disposed;

    public LlamaServerSidecar(HelpersConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config.Bundled.Clone();
        _resolvedBinary = ResolveExecutable(_config.BinaryPath);
        _resolvedModelPath = HelpersConfigStore.ResolveModelPath(config);
        _processExitHandler = (_, _) => Stop();
        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public int? Port
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false } ? _port : null;
            }
        }
    }

    public int? ProcessId
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false } ? _process.Id : null;
            }
        }
    }

    public string? BaseUrl
    {
        get
        {
            int? port = Port;
            return port is int p ? $"http://127.0.0.1:{p}/v1" : null;
        }
    }

    public int RestartCount
    {
        get
        {
            lock (_gate)
            {
                return _restartCount;
            }
        }
    }

    /// <summary>Builds the exact argv list passed to <c>llama-server</c> (no shell interpolation).</summary>
    public static List<string> BuildArguments(
        BundledSidecarConfig config,
        int port,
        string? resolvedModelPath)
    {
        List<string> args =
        [
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
        ];

        if (!string.IsNullOrWhiteSpace(config.ModelsPresetPath))
        {
            args.Add("--models-preset");
            args.Add(Path.GetFullPath(config.ModelsPresetPath));
        }
        else if (!string.IsNullOrWhiteSpace(resolvedModelPath))
        {
            args.Add("--model");
            args.Add(Path.GetFullPath(resolvedModelPath));
        }

        if (config.ContextSize > 0)
        {
            args.Add("--ctx-size");
            args.Add(config.ContextSize.ToString(CultureInfo.InvariantCulture));
        }

        args.Add("--flash-attn");
        args.Add(config.FlashAttention ? "on" : "off");

        if (!string.IsNullOrWhiteSpace(config.Reasoning))
        {
            args.Add("--reasoning");
            args.Add(config.Reasoning.Trim());
        }

        foreach (string extra in config.ExtraArgs)
        {
            if (!string.IsNullOrWhiteSpace(extra))
            {
                args.Add(extra);
            }
        }

        return args;
    }

    public async Task<SidecarStartResult> EnsureStartedAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Fast path: already running and responsive.
        string? existingUrl = BaseUrl;
        if (existingUrl is not null)
        {
            using LocalInferenceClient probe = new(existingUrl, timeout: TimeSpan.FromMilliseconds(1500));
            InferenceHealth health = await probe.CheckHealthAsync(ct).ConfigureAwait(false);
            if (health.Healthy)
            {
                return new SidecarStartResult(true, existingUrl, Port, ProcessId, health.Models);
            }
        }

        if (!ExecutableExists(_resolvedBinary))
        {
            return new SidecarStartResult(
                Ready: false,
                BaseUrl: null,
                Port: null,
                ProcessId: null,
                Models: [],
                Error: $"Bundled llama-server binary not found at '{_resolvedBinary}'. Install it with 'tales helpers install' or set bundled.binary_path.");
        }

        if (string.IsNullOrWhiteSpace(_config.ModelsPresetPath)
            && string.IsNullOrWhiteSpace(_resolvedModelPath)
            && _config.ExtraArgs.Count == 0)
        {
            return new SidecarStartResult(
                Ready: false,
                BaseUrl: null,
                Port: null,
                ProcessId: null,
                Models: [],
                Error: $"No model or preset configured for bundled sidecar (expected GGUF in '{HelpersConfigStore.DefaultModelsDir()}' or bundled.models_preset / bundled.model_path).");
        }

        // Handle dead previous process with bounded restart backoff.
        int backoffMs = 0;
        lock (_gate)
        {
            if (_process is not null)
            {
                bool hadExited = _process.HasExited;
                CleanupProcessLocked();
                if (hadExited)
                {
                    if (_restartCount >= _config.MaxRestarts)
                    {
                        return new SidecarStartResult(
                            Ready: false,
                            BaseUrl: null,
                            Port: null,
                            ProcessId: null,
                            Models: [],
                            Error: $"Bundled sidecar exceeded max_restarts ({_config.MaxRestarts}). Last output: {FormatRecentOutputLocked()}");
                    }

                    _restartCount++;
                    backoffMs = Math.Min(2000, 250 * (1 << Math.Min(_restartCount - 1, 4)));
                }
            }
        }

        if (backoffMs > 0)
        {
            await Task.Delay(backoffMs, ct).ConfigureAwait(false);
        }

        int port = AllocateLoopbackPort();
        List<string> args = BuildArguments(_config, port, _resolvedModelPath);

        ProcessStartInfo psi = new()
        {
            FileName = _resolvedBinary,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        Process proc = new() { StartInfo = psi, EnableRaisingEvents = false };
        proc.OutputDataReceived += (_, e) => AppendOutput(e.Data);
        proc.ErrorDataReceived += (_, e) => AppendOutput(e.Data);

        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _recentOutput.Clear();
                if (!proc.Start())
                {
                    proc.Dispose();
                    return new SidecarStartResult(false, null, null, null, [], $"Failed to start '{_resolvedBinary}'.");
                }

                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                _process = proc;
                _port = port;
            }
        }
        catch (Exception ex)
        {
            proc.Dispose();
            return new SidecarStartResult(false, null, null, null, [], $"Could not launch '{_resolvedBinary}': {ex.Message}");
        }

        string url = $"http://127.0.0.1:{port}/v1";
        Stopwatch sw = Stopwatch.StartNew();
        using LocalInferenceClient client = new(url, timeout: TimeSpan.FromMilliseconds(1000));

        while (sw.ElapsedMilliseconds < _config.StartupTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            if (proc.HasExited)
            {
                int exitCode = proc.ExitCode;
                string tail = SnapshotRecentOutput();
                Stop();
                return new SidecarStartResult(
                    Ready: false,
                    BaseUrl: null,
                    Port: null,
                    ProcessId: null,
                    Models: [],
                    Error: $"Bundled sidecar exited early with code {exitCode}. {tail}".Trim());
            }

            InferenceHealth health = await client.CheckHealthAsync(ct).ConfigureAwait(false);
            if (health.Healthy)
            {
                return new SidecarStartResult(true, url, port, proc.Id, health.Models);
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        string timeoutTail = SnapshotRecentOutput();
        Stop();
        return new SidecarStartResult(
            Ready: false,
            BaseUrl: null,
            Port: null,
            ProcessId: null,
            Models: [],
            Error: $"Bundled sidecar did not become healthy on {url} within {_config.StartupTimeoutMs}ms. {timeoutTail}".Trim());
    }

    public void Stop()
    {
        lock (_gate)
        {
            CleanupProcessLocked();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
        Stop();
    }

    private void AppendOutput(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        lock (_gate)
        {
            _recentOutput.Enqueue(line);
            while (_recentOutput.Count > 32)
            {
                _recentOutput.Dequeue();
            }
        }
    }

    private string SnapshotRecentOutput()
    {
        lock (_gate)
        {
            return FormatRecentOutputLocked();
        }
    }

    private string FormatRecentOutputLocked() =>
        _recentOutput.Count == 0 ? "" : string.Join(" | ", _recentOutput.TakeLast(4));

    private void CleanupProcessLocked()
    {
        if (_process is null)
        {
            return;
        }

        Process proc = _process;
        _process = null;
        _port = 0;

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(2000);
            }
        }
        catch
        {
            // Process may have exited concurrently; best-effort cleanup.
        }
        finally
        {
            proc.Dispose();
        }
    }

    private static int AllocateLoopbackPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string ResolveExecutable(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return HelpersConfigStore.DefaultBinaryPath();
        }

        string trimmed = configuredPath.Trim();
        return trimmed.Contains(Path.DirectorySeparatorChar) || trimmed.Contains(Path.AltDirectorySeparatorChar)
            ? Path.GetFullPath(trimmed)
            : trimmed;
    }

    private static bool ExecutableExists(string binary)
    {
        if (File.Exists(binary))
        {
            return true;
        }

        if (binary.Contains(Path.DirectorySeparatorChar) || binary.Contains(Path.AltDirectorySeparatorChar))
        {
            return false;
        }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir, binary);
            if (File.Exists(candidate))
            {
                return true;
            }

            if (OperatingSystem.IsWindows() && !binary.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && File.Exists(candidate + ".exe"))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Result of installing or verifying a binary/GGUF file in user app-data.</summary>
public sealed record SidecarInstallResult(
    bool Ok,
    string DestinationPath,
    string? Sha256,
    long BytesWritten,
    bool AlreadyPresent,
    string? Error = null);

/// <summary>
/// Downloads and SHA-256 verifies optional <c>llama-server</c> binaries and GGUF weights
/// into user app-data strictly outside base installs and <c>.rpak</c> bundles.
/// </summary>
public static class SidecarInstaller
{
    public static string ComputeSha256(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool VerifySha256(string filePath, string expectedSha256)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        string actual = ComputeSha256(filePath);
        return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<SidecarInstallResult> DownloadVerifiedAsync(
        string url,
        string destinationPath,
        string? expectedSha256 = null,
        bool markExecutable = false,
        HttpClient? http = null,
        CancellationToken ct = default)
    {
        string fullDest = Path.GetFullPath(destinationPath);
        if (File.Exists(fullDest) && !string.IsNullOrWhiteSpace(expectedSha256) && VerifySha256(fullDest, expectedSha256))
        {
            long existingSize = new FileInfo(fullDest).Length;
            return new SidecarInstallResult(true, fullDest, expectedSha256.Trim().ToLowerInvariant(), existingSize, AlreadyPresent: true);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
        {
            return new SidecarInstallResult(false, fullDest, null, 0, false, $"Download URL '{url}' must be http:// or https://.");
        }

        string? dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{fullDest}.{Guid.NewGuid():N}.part";
        bool ownsHttp = http is null;
        HttpClient client = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

        try
        {
            using HttpResponseMessage response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new SidecarInstallResult(
                    false,
                    fullDest,
                    null,
                    0,
                    false,
                    $"Download failed with HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            long bytesWritten = 0;
            await using (Stream src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (FileStream dst = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    bytesWritten += read;
                }
            }

            string actualSha = ComputeSha256(tempPath);
            if (!string.IsNullOrWhiteSpace(expectedSha256)
                && !string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(tempPath);
                return new SidecarInstallResult(
                    false,
                    fullDest,
                    actualSha,
                    bytesWritten,
                    false,
                    $"SHA-256 mismatch for '{url}': expected {expectedSha256.Trim().ToLowerInvariant()}, got {actualSha}.");
            }

            File.Move(tempPath, fullDest, overwrite: true);
            if (markExecutable && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    fullDest,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            return new SidecarInstallResult(true, fullDest, actualSha, bytesWritten, AlreadyPresent: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            return new SidecarInstallResult(false, fullDest, null, 0, false, ex.Message);
        }
        finally
        {
            if (ownsHttp)
            {
                client.Dispose();
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }
}
