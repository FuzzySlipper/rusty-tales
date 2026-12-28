using System.Text.Json.Serialization;

namespace RustyTales.Inference;

/// <summary>Serializable runtime status snapshot for CLI <c>tales helpers status --json</c> and Game projections.</summary>
public sealed class HelpersStatus
{
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "disabled";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("config_path")]
    public string ConfigPath { get; set; } = "";

    [JsonPropertyName("base_url")]
    public string? BaseUrl { get; set; }

    [JsonPropertyName("sidecar_running")]
    public bool SidecarRunning { get; set; }

    [JsonPropertyName("sidecar_pid")]
    public int? SidecarPid { get; set; }

    [JsonPropertyName("sidecar_binary")]
    public string? SidecarBinary { get; set; }

    [JsonPropertyName("sidecar_binary_present")]
    public bool SidecarBinaryPresent { get; set; }

    [JsonPropertyName("healthy")]
    public bool Healthy { get; set; }

    [JsonPropertyName("models")]
    public List<string> Models { get; set; } = [];

    [JsonPropertyName("sir")]
    public HelpersRoleConfig Sir { get; set; } = new();

    [JsonPropertyName("osiris")]
    public HelpersRoleConfig Osiris { get; set; } = new();

    [JsonPropertyName("porter")]
    public HelpersRoleConfig Porter { get; set; } = new();

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

/// <summary>
/// Single lifecycle owner for optional local specialist inference helpers (Sir, Osiris, Porter).
/// Shared by <c>RustyTales.Game</c> and <c>RustyTales.Cli</c>; defaults to <see cref="HelpersMode.Disabled"/>
/// with zero network or process activity until explicitly opted in.
/// </summary>
public sealed class HelpersHost : IDisposable
{
    private readonly HttpMessageHandler? _testHandler;
    private readonly string _configPath;
    private readonly OsirisRulingCache _osirisCache;
    private HelpersConfig _config;
    private LlamaServerSidecar? _sidecar;
    private LocalInferenceClient? _client;
    private string? _clientBaseUrl;
    private string? _lastError;
    private bool _disposed;

    public HelpersHost(
        HelpersConfig? config = null,
        string? configPath = null,
        HttpMessageHandler? testHandler = null)
    {
        _configPath = configPath ?? HelpersConfigStore.DefaultConfigPath();
        _config = (config ?? new HelpersConfig()).Clone();
        _osirisCache = new OsirisRulingCache(_config.OsirisAuditLogPath);
        _testHandler = testHandler;
    }

    public static HelpersHost LoadFromDisk(string? configPath = null, Action<string>? onWarning = null)
    {
        string path = configPath ?? HelpersConfigStore.DefaultConfigPath();
        return new HelpersHost(HelpersConfigStore.Load(path, onWarning), path);
    }

    public HelpersConfig Config => _config.Clone();

    public HelpersMode Mode => _config.ParsedMode;

    public string ConfigPath => _configPath;

    public bool IsEnabled => Mode != HelpersMode.Disabled;

    public bool IsSirActive => IsEnabled && _config.Sir.Enabled;

    public bool IsOsirisActive => IsEnabled && _config.Osiris.Enabled;

    public bool IsPorterActive => IsEnabled && _config.Porter.Enabled;

    public bool IsSidecarRunning => _sidecar?.IsRunning == true;

    public string? ActiveBaseUrl => Mode switch
    {
        HelpersMode.Remote => LocalInferenceClient.NormalizeV1BaseUrl(_config.Remote.BaseUrl),
        HelpersMode.Bundled => _sidecar?.BaseUrl,
        _ => null,
    };

    public string? LastError => _lastError;

    public OsirisRulingCache OsirisCache => _osirisCache;

    public void ApplyConfig(HelpersConfig next)
    {
        ArgumentNullException.ThrowIfNull(next);
        ObjectDisposedException.ThrowIf(_disposed, this);

        StopSidecar();
        DisposeClient();
        _config = next.Clone();
        _osirisCache.AuditLogPath = _config.OsirisAuditLogPath;
        _lastError = null;
    }

    public async Task<HelpersStatus> GetStatusAsync(bool probeHealth = true, CancellationToken ct = default)
    {
        HelpersMode mode = Mode;
        string binaryPath = HelpersConfigStore.ResolveBinaryPath(_config);
        HelpersStatus status = new()
        {
            Mode = HelpersConfig.FormatMode(mode),
            Enabled = mode != HelpersMode.Disabled,
            ConfigPath = _configPath,
            BaseUrl = ActiveBaseUrl,
            SidecarRunning = _sidecar?.IsRunning == true,
            SidecarPid = _sidecar?.ProcessId,
            SidecarBinary = binaryPath,
            SidecarBinaryPresent = File.Exists(binaryPath),
            Sir = _config.Sir.Clone(),
            Osiris = _config.Osiris.Clone(),
            Porter = _config.Porter.Clone(),
            Error = _lastError,
        };

        if (!probeHealth || mode == HelpersMode.Disabled)
        {
            return status;
        }

        string? url = ActiveBaseUrl;
        if (url is null)
        {
            return status;
        }

        using LocalInferenceClient probe = CreateClient(url);
        InferenceHealth health = await probe.CheckHealthAsync(ct).ConfigureAwait(false);
        status.Healthy = health.Healthy;
        status.Models = [.. health.Models];
        if (!health.Healthy)
        {
            status.Error = health.Error;
        }

        return status;
    }

    public async Task<LocalInferenceClient?> EnsureClientAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        HelpersMode mode = Mode;
        if (mode == HelpersMode.Disabled)
        {
            return null;
        }

        string? targetUrl;
        if (mode == HelpersMode.Remote)
        {
            targetUrl = LocalInferenceClient.NormalizeV1BaseUrl(_config.Remote.BaseUrl);
        }
        else
        {
            _sidecar ??= new LlamaServerSidecar(_config);
            SidecarStartResult start = await _sidecar.EnsureStartedAsync(ct).ConfigureAwait(false);
            if (!start.Ready || string.IsNullOrWhiteSpace(start.BaseUrl))
            {
                _lastError = start.Error ?? "Bundled llama-server sidecar failed to start.";
                return null;
            }

            targetUrl = start.BaseUrl;
        }

        if (_client is null || !string.Equals(_clientBaseUrl, targetUrl, StringComparison.Ordinal))
        {
            DisposeClient();
            _client = CreateClient(targetUrl);
            _clientBaseUrl = targetUrl;
        }

        _lastError = null;
        return _client;
    }

    public async Task<SirDecision> RouteSirAsync(string rawInput, SirContext context, CancellationToken ct = default)
    {
        if (!IsSirActive)
        {
            return new SirDecision(SirOutcome.None, null, 0.0);
        }

        LocalInferenceClient? client = await EnsureClientAsync(ct).ConfigureAwait(false);
        if (client is null)
        {
            return new SirDecision(SirOutcome.None, null, 0.0, Error: _lastError);
        }

        SirDecision decision = await SpecialistRouter.RouteSirAsync(client, _config.Sir, rawInput, context, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(decision.Error))
        {
            _lastError = decision.Error;
        }

        return decision;
    }

    public SirDecision RouteSirSync(string rawInput, SirContext context) =>
        RouteSirAsync(rawInput, context).GetAwaiter().GetResult();

    public async Task<OsirisDecision> ResolveOsirisAsync(OsirisRequest request, CancellationToken ct = default)
    {
        if (!IsOsirisActive)
        {
            return new OsirisDecision(false, null, 0.0);
        }

        LocalInferenceClient? client = await EnsureClientAsync(ct).ConfigureAwait(false);
        if (client is null)
        {
            return new OsirisDecision(false, null, 0.0, Error: _lastError);
        }

        return await SpecialistRouter.ResolveOsirisAsync(client, _config.Osiris, request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Full closed-vocabulary 3-way Osiris adjudication backed by the state-conditioned
    /// <see cref="OsirisCache"/> and structured audit log (#13094 / #13095 / #13096).
    /// </summary>
    public async Task<OsirisAdjudication> AdjudicateOsirisAsync(
        OsirisAdjudicationRequest request,
        CancellationToken ct = default)
    {
        string stateKey = OsirisRulingCache.ComputeStateKey(request);
        if (!IsOsirisActive)
        {
            return new OsirisAdjudication(OsirisVerdict.None, OsirisDecisionPath.Fallback, stateKey, 0.0, 0.0, []);
        }

        if (_osirisCache.TryGet(stateKey, out OsirisAdjudication? cached) && cached is not null)
        {
            _osirisCache.Record(BuildAuditRecord(request, cached));
            return cached;
        }

        LocalInferenceClient? client = await EnsureClientAsync(ct).ConfigureAwait(false);
        if (client is null)
        {
            OsirisAdjudication offline = new(
                OsirisVerdict.None,
                OsirisDecisionPath.Fallback,
                stateKey,
                0.0,
                0.0,
                [],
                Error: _lastError);
            _osirisCache.Record(BuildAuditRecord(request, offline));
            return offline;
        }

        OsirisAdjudication ruling = await OsirisAdjudicator.AdjudicateAsync(
            client,
            _config.Osiris,
            request,
            stateKey,
            ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(ruling.Error))
        {
            _lastError = ruling.Error;
        }

        _osirisCache.Store(stateKey, ruling);
        _osirisCache.Record(BuildAuditRecord(request, ruling));
        return ruling;
    }

    public OsirisAdjudication AdjudicateOsirisSync(OsirisAdjudicationRequest request) =>
        AdjudicateOsirisAsync(request).GetAwaiter().GetResult();

    public void RecordFastRuleAudit(
        string moduleId,
        string verb,
        string rawInput,
        string stateKey,
        OsirisVerdict verdict = OsirisVerdict.Matched,
        double latencyMs = 0.0,
        string? reason = null)
    {
        _osirisCache.Record(new OsirisAuditRecord(
            DateTimeOffset.UtcNow.ToString("O"),
            moduleId,
            verb,
            rawInput,
            OsirisDecisionPath.FastRule,
            verdict,
            stateKey,
            latencyMs,
            1.0,
            "local",
            verdict == OsirisVerdict.Matched ? 1 : 0,
            Reason: reason));
    }

    private static OsirisAuditRecord BuildAuditRecord(OsirisAdjudicationRequest request, OsirisAdjudication ruling) =>
        new(
            DateTimeOffset.UtcNow.ToString("O"),
            request.ModuleId,
            request.Verb,
            request.RawInput,
            ruling.Path,
            ruling.Verdict,
            ruling.StateKey,
            ruling.LatencyMs,
            ruling.Confidence,
            ruling.BlastRadius,
            ruling.Operations.Count,
            ruling.MissingConcepts,
            ruling.InvalidReason ?? ruling.NarrationText,
            ruling.Error);

    public async Task<PorterDecision> SuggestPorterAsync(PorterRequest request, CancellationToken ct = default)
    {
        if (!IsPorterActive)
        {
            return new PorterDecision(false, null, 0.0);
        }

        LocalInferenceClient? client = await EnsureClientAsync(ct).ConfigureAwait(false);
        if (client is null)
        {
            return new PorterDecision(false, null, 0.0, Error: _lastError);
        }

        return await SpecialistRouter.SuggestPorterAsync(client, _config.Porter, request, ct).ConfigureAwait(false);
    }

    public void StopSidecar()
    {
        if (_sidecar is not null)
        {
            _sidecar.Dispose();
            _sidecar = null;
        }

        if (Mode == HelpersMode.Bundled)
        {
            DisposeClient();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopSidecar();
        DisposeClient();
    }

    private LocalInferenceClient CreateClient(string baseUrl)
    {
        TimeSpan timeout = TimeSpan.FromMilliseconds(Math.Clamp(_config.Remote.TimeoutMs, 250, 120_000));
        string? apiKey = Mode == HelpersMode.Remote ? _config.Remote.ApiKey : null;
        return new LocalInferenceClient(baseUrl, apiKey, timeout, _testHandler);
    }

    private void DisposeClient()
    {
        if (_client is not null)
        {
            _client.Dispose();
            _client = null;
            _clientBaseUrl = null;
        }
    }
}
