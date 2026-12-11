using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RustyTales.Kernel.Modules;

namespace RustyTales.Cli;

/// <summary>
/// Manages an on-demand embedded <c>puppet-studio serve</c> HTTP process for
/// <see cref="WorkbenchServer"/>, exposing workspace discovery, start/stop lifecycle,
/// one-click tight-union sheet export into the active module, preview bakes, and guaranteed teardown.
/// </summary>
internal sealed class PuppetStudioSession : IDisposable
{
    private readonly string _modulePath;
    private readonly string? _explicitWorkspace;
    private readonly object _lock = new();
    private static readonly HttpClient HealthClient = new() { Timeout = TimeSpan.FromSeconds(2) };

    private Process? _process;
    private string? _activeWorkspace;
    private readonly string _bindHost;
    private string? _activeUrl;
    private int _activePort;
    private bool _disposed;
    private PreviewBake? _bake;

    /// <summary>The Triage Wall draws each rig from this clip's bake, and each wardrobe look from its own.</summary>
    public const string PreviewClip = "combat_reel";

    private const int BakeTimeoutMs = 300_000;

    /// <summary>
    /// One background run over a workspace's rigs (<c>puppet-studio build --bake --frames</c>) and
    /// wardrobes (<c>puppet-studio wardrobe looks</c>); read and changed under the session lock.
    /// </summary>
    private sealed class PreviewBake
    {
        public required string Workspace { get; init; }
        public required bool MissingOnly { get; init; }
        public required List<string> Pending { get; init; }
        public int Total { get; init; }
        public string? Current { get; set; }
        public List<string> Baked { get; } = [];
        public List<object> Failed { get; } = [];
        public bool Running { get; set; } = true;

        public object Report() => new
        {
            running = Running,
            workspace = Workspace,
            missingOnly = MissingOnly,
            total = Total,
            done = Baked.Count + Failed.Count,
            current = Current,
            baked = Baked.ToList(),
            failed = Failed.ToList(),
        };
    }

    /// <param name="bindHost">Where puppet-studio listens: loopback, or 0.0.0.0 when the Workbench serves the LAN so its iframe loads from there too.</param>
    public PuppetStudioSession(string modulePath, string? explicitWorkspace = null, string bindHost = "127.0.0.1")
    {
        _modulePath = Path.GetFullPath(modulePath);
        _bindHost = bindHost;
        _explicitWorkspace = string.IsNullOrWhiteSpace(explicitWorkspace) ? null : Path.GetFullPath(explicitWorkspace);
    }

    public object GetStatus()
    {
        string? executable = PuppetBridge.FindExecutable(_modulePath);
        List<string> workspaces = PuppetBridge.DiscoverWorkspaces(_modulePath, _explicitWorkspace);
        if (workspaces.Count == 0 && executable is not null)
        {
            // Offer puppet-studio's bundled examples/poselock-trio as a ready-to-explore fallback workspace when present.
            string? repoRoot = Path.GetDirectoryName(Path.GetDirectoryName(executable));
            if (repoRoot is not null)
            {
                string exampleWs = Path.Combine(repoRoot, "examples", "poselock-trio");
                if (Directory.Exists(exampleWs) && PuppetBridge.ListCharacterDirs(exampleWs).Count > 0)
                {
                    workspaces.Add(exampleWs);
                }
            }
        }

        bool running;
        string? url;
        int port;
        string? workspace;
        object? bake;
        lock (_lock)
        {
            if (_process is not null && _process.HasExited)
            {
                CleanupProcessLocked();
            }

            running = _process is not null;
            url = _activeUrl;
            port = _activePort;
            workspace = _activeWorkspace;
            bake = _bake?.Report();
        }

        string? inspectWs = workspace ?? workspaces.FirstOrDefault();
        List<PuppetBridge.PuppetCharacterSummary> characters = inspectWs is not null
            ? PuppetBridge.ListCharacterDirs(inspectWs).Select(PuppetBridge.ReadCharacterSummary).ToList()
            : [];
        List<string> wardrobes = inspectWs is not null ? PuppetBridge.ListWardrobeDirs(inspectWs) : [];

        return new
        {
            ok = true,
            available = executable is not null,
            executable,
            running,
            url,
            port,
            workspace = inspectWs,
            workspaces,
            moduleDir = Directory.Exists(_modulePath) ? _modulePath : null,
            openFlagCount = characters.Sum(c => c.OpenFlags),
            missingPreviews = characters.Where(c => !c.BakedClips.Contains(PreviewClip)).Select(c => c.Id)
                .Concat(wardrobes.Where(PuppetBridge.WardrobeLacksLookPreviews).Select(Path.GetFileName))
                .ToList(),
            characters,
            bake,
        };
    }

    /// <summary>
    /// Starts baking previews in the background: every rig and wardrobe look in the workspace, or
    /// with <paramref name="missingOnly"/> only rigs without a <see cref="PreviewClip"/> bake and
    /// wardrobes' looks without a preview.
    /// A bake already running is left to finish; the status reports either one.
    /// </summary>
    public (bool Ok, string? Error, object Status) BakePreviews(bool missingOnly, string? requestedWorkspace = null)
    {
        string? executable = PuppetBridge.FindExecutable(_modulePath);
        if (executable is null)
        {
            return (false, "puppet-studio executable was not found, so there is nothing to bake previews with. Clone it beside this repository (../puppet-studio), set PUPPET_STUDIO, or put it on PATH.", GetStatus());
        }

        string? workspace;
        lock (_lock)
        {
            workspace = !string.IsNullOrWhiteSpace(requestedWorkspace)
                ? Path.GetFullPath(requestedWorkspace)
                : _activeWorkspace ?? _explicitWorkspace ?? PuppetBridge.DiscoverWorkspaces(_modulePath, null).FirstOrDefault();
        }

        if (workspace is null || !Directory.Exists(workspace))
        {
            return (false, "No puppet workspace to bake: this module has no source/puppets/ folder of rigs.", GetStatus());
        }

        List<string> rigs = PuppetBridge.ListCharacterDirs(workspace)
            .Where(dir => !missingOnly || !PuppetBridge.ReadCharacterSummary(dir).BakedClips.Contains(PreviewClip))
            .Concat(PuppetBridge.ListWardrobeDirs(workspace).Where(dir => !missingOnly || PuppetBridge.WardrobeLacksLookPreviews(dir)))
            .ToList();
        PreviewBake run = new() { Workspace = workspace, MissingOnly = missingOnly, Pending = rigs, Total = rigs.Count };
        lock (_lock)
        {
            if (_disposed)
            {
                return (false, "Workbench is shutting down.", GetStatus());
            }

            if (_bake is { Running: true })
            {
                return (true, null, GetStatus());
            }

            _bake = run;
            run.Running = rigs.Count > 0;
        }

        if (rigs.Count > 0)
        {
            Thread worker = new(() => RunBake(executable, run)) { IsBackground = true, Name = "puppet preview bake" };
            worker.Start();
        }

        return (true, null, GetStatus());
    }

    private void RunBake(string executable, PreviewBake run)
    {
        foreach (string rig in run.Pending)
        {
            string id = Path.GetFileName(rig);
            lock (_lock)
            {
                if (_disposed)
                {
                    break;
                }

                run.Current = id;
            }

            string[] args = PuppetBridge.IsWardrobeDir(rig)
                ? ["wardrobe", "looks", rig, .. run.MissingOnly ? new[] { "--missing" } : []]
                : ["build", rig, "--bake", "--frames", "--animation", PreviewClip];
            PuppetBridge.PuppetToolResult built = PuppetBridge.RunTool(executable, args, rig, BakeTimeoutMs);
            lock (_lock)
            {
                if (built.Ok)
                {
                    run.Baked.Add(id);
                }
                else
                {
                    // Wardrobe commands report as JSON on stdout; builds on stderr.
                    string error = built.Json?["error"]?.GetValue<string>()
                        ?? (built.Stderr.Trim() is { Length: > 0 } stderr ? stderr.Split('\n')[^1] : $"puppet-studio {args[0]} exited with {built.ExitCode}");
                    run.Failed.Add(new { id, error });
                }
            }
        }

        lock (_lock)
        {
            run.Current = null;
            run.Running = false;
        }
    }

    public (bool Ok, string? Error, object Status) Start(string? requestedWorkspace = null)
    {
        string? executable = PuppetBridge.FindExecutable(_modulePath);
        if (executable is null)
        {
            return (false, "puppet-studio executable was not found. Clone it beside this repository (../puppet-studio), set PUPPET_STUDIO to its checkout (or PUPPET_STUDIO_BIN to bin/puppet-studio), or put it on PATH.", GetStatus());
        }

        string? workspace = !string.IsNullOrWhiteSpace(requestedWorkspace)
            ? Path.GetFullPath(requestedWorkspace)
            : _explicitWorkspace ?? PuppetBridge.DiscoverWorkspaces(_modulePath, null).FirstOrDefault();

        if (workspace is null)
        {
            string? repoRoot = Path.GetDirectoryName(Path.GetDirectoryName(executable));
            if (repoRoot is not null)
            {
                string exampleWs = Path.Combine(repoRoot, "examples", "poselock-trio");
                if (Directory.Exists(exampleWs))
                {
                    workspace = exampleWs;
                }
            }
        }

        if (workspace is null || !Directory.Exists(workspace))
        {
            return (false, "No puppet workspace directory found. Pass --puppets <dir> or enter a directory containing puppet character folders.", GetStatus());
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return (false, "Workbench is shutting down.", GetStatus());
            }

            if (_process is not null && !_process.HasExited && string.Equals(_activeWorkspace, workspace, StringComparison.Ordinal))
            {
                return (true, null, GetStatus());
            }

            StopLocked();
        }

        int port = PickFreePort();
        string url = $"http://127.0.0.1:{port}";

        ProcessStartInfo psi = new()
        {
            FileName = executable,
            WorkingDirectory = workspace,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add(workspace);
        psi.ArgumentList.Add("--host");
        psi.ArgumentList.Add(_bindHost);
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch '{executable}'.");
        // Drain stdout/stderr asynchronously so buffers never block the child HTTP server.
        List<string> stderrLines = [];
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (stderrLines)
                {
                    if (stderrLines.Count < 20)
                    {
                        stderrLines.Add(e.Data);
                    }
                }
            }
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        bool healthy = WaitForHealth(url, proc, TimeSpan.FromSeconds(15));
        if (!healthy)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore kill races.
            }

            proc.Dispose();
            string errDetail;
            lock (stderrLines)
            {
                errDetail = string.Join(" | ", stderrLines);
            }

            return (false, $"puppet-studio serve failed to become healthy at {url}.{(string.IsNullOrWhiteSpace(errDetail) ? "" : " " + errDetail)}", GetStatus());
        }

        lock (_lock)
        {
            if (_disposed)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch
                {
                }

                proc.Dispose();
                return (false, "Workbench shut down during startup.", GetStatus());
            }

            _process = proc;
            _activeWorkspace = workspace;
            _activeUrl = url;
            _activePort = port;
        }

        return (true, null, GetStatus());
    }

    public object Stop()
    {
        lock (_lock)
        {
            StopLocked();
        }

        return GetStatus();
    }

    public PuppetBridge.ExportSheetResult ExportCharacter(
        string characterId,
        string? workspaceOverride = null,
        string? clips = null,
        int? targetHeight = 160,
        double worldHeight = 1.0,
        string faces = "right",
        string sampling = "linear",
        bool rebake = false)
    {
        if (!Directory.Exists(_modulePath) || !File.Exists(Path.Combine(_modulePath, "module.json")))
        {
            throw new InvalidOperationException("Export requires an editable module directory (not a read-only .rpak container).");
        }

        string? workspace;
        lock (_lock)
        {
            workspace = workspaceOverride ?? _activeWorkspace;
        }

        workspace ??= _explicitWorkspace ?? PuppetBridge.DiscoverWorkspaces(_modulePath, null).FirstOrDefault();
        if (workspace is null)
        {
            throw new InvalidOperationException("No active puppet workspace.");
        }

        string charDir = Path.GetFullPath(Path.Combine(workspace, characterId));
        if (!PuppetBridge.IsCharacterDir(charDir))
        {
            throw new InvalidOperationException($"Character '{characterId}' was not found in '{workspace}'.");
        }

        return PuppetBridge.ExportSheet(new PuppetBridge.ExportSheetOptions(
            CharacterDir: charDir,
            ModuleDir: _modulePath,
            AssetId: characterId,
            Clips: PuppetBridge.ParseClipSpecs(clips),
            TargetHeight: targetHeight,
            WorldHeight: worldHeight,
            Faces: faces,
            Sampling: sampling,
            Rebake: rebake));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            StopLocked();
        }
    }

    private void StopLocked()
    {
        if (_process is null)
        {
            return;
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(3000);
            }
        }
        catch
        {
            // Ignore shutdown races.
        }

        CleanupProcessLocked();
    }

    private void CleanupProcessLocked()
    {
        try
        {
            _process?.Dispose();
        }
        catch
        {
        }

        _process = null;
        _activeWorkspace = null;
        _activeUrl = null;
        _activePort = 0;
    }

    private static bool WaitForHealth(string baseUrl, Process proc, TimeSpan timeout)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (proc.HasExited)
            {
                return false;
            }

            try
            {
                using HttpResponseMessage resp = HealthClient.GetAsync($"{baseUrl}/api/health").GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode)
                {
                    return true;
                }
            }
            catch
            {
                // Still starting up.
            }

            Thread.Sleep(150);
        }

        return false;
    }

    private static int PickFreePort()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
