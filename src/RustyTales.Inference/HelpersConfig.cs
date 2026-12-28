using System.Text.Json;
using System.Text.Json.Serialization;

namespace RustyTales.Inference;

/// <summary>Execution mode for optional local specialist inference helpers (Sir, Osiris, Porter).</summary>
public enum HelpersMode
{
    /// <summary>Helpers completely disabled (default). Zero network calls, zero child processes.</summary>
    Disabled,

    /// <summary>Connect to an external OpenAI-compatible endpoint (LAN Den router, Lemonade, Ollama, vLLM).</summary>
    Remote,

    /// <summary>Manage a local loopback <c>llama-server</c> child process on an ephemeral port.</summary>
    Bundled,
}

/// <summary>Per-role enablement, model override, and confidence thresholds for one specialist role.</summary>
public sealed class HelpersRoleConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("auto_execute_threshold")]
    public double AutoExecuteThreshold { get; set; } = 0.85;

    [JsonPropertyName("confirm_threshold")]
    public double ConfirmThreshold { get; set; } = 0.50;

    public HelpersRoleConfig Clone() => new()
    {
        Enabled = Enabled,
        Model = Model,
        AutoExecuteThreshold = AutoExecuteThreshold,
        ConfirmThreshold = ConfirmThreshold,
    };
}

/// <summary>Configuration for connecting to an external OpenAI-compatible server in <see cref="HelpersMode.Remote"/> mode.</summary>
public sealed class RemoteInferenceConfig
{
    [JsonPropertyName("base_url")]
    public string BaseUrl { get; set; } = "http://127.0.0.1:8080/v1";

    [JsonPropertyName("api_key")]
    public string? ApiKey { get; set; }

    [JsonPropertyName("timeout_ms")]
    public int TimeoutMs { get; set; } = 4000;

    public RemoteInferenceConfig Clone() => new()
    {
        BaseUrl = BaseUrl,
        ApiKey = ApiKey,
        TimeoutMs = TimeoutMs,
    };
}

/// <summary>Configuration for the managed loopback <c>llama-server</c> sidecar in <see cref="HelpersMode.Bundled"/> mode.</summary>
public sealed class BundledSidecarConfig
{
    [JsonPropertyName("binary_path")]
    public string? BinaryPath { get; set; }

    [JsonPropertyName("binary_url")]
    public string? BinaryUrl { get; set; }

    [JsonPropertyName("binary_sha256")]
    public string? BinarySha256 { get; set; }

    [JsonPropertyName("models_dir")]
    public string? ModelsDir { get; set; }

    [JsonPropertyName("models_preset")]
    public string? ModelsPresetPath { get; set; }

    [JsonPropertyName("model_path")]
    public string? ModelPath { get; set; }

    [JsonPropertyName("model_url")]
    public string? ModelUrl { get; set; }

    [JsonPropertyName("model_sha256")]
    public string? ModelSha256 { get; set; }

    [JsonPropertyName("ctx_size")]
    public int ContextSize { get; set; } = 4096;

    [JsonPropertyName("flash_attn")]
    public bool FlashAttention { get; set; } = true;

    [JsonPropertyName("reasoning")]
    public string Reasoning { get; set; } = "off";

    [JsonPropertyName("extra_args")]
    public List<string> ExtraArgs { get; set; } = [];

    [JsonPropertyName("startup_timeout_ms")]
    public int StartupTimeoutMs { get; set; } = 15000;

    [JsonPropertyName("max_restarts")]
    public int MaxRestarts { get; set; } = 3;

    public BundledSidecarConfig Clone() => new()
    {
        BinaryPath = BinaryPath,
        BinaryUrl = BinaryUrl,
        BinarySha256 = BinarySha256,
        ModelsDir = ModelsDir,
        ModelsPresetPath = ModelsPresetPath,
        ModelPath = ModelPath,
        ModelUrl = ModelUrl,
        ModelSha256 = ModelSha256,
        ContextSize = ContextSize,
        FlashAttention = FlashAttention,
        Reasoning = Reasoning,
        ExtraArgs = [.. ExtraArgs],
        StartupTimeoutMs = StartupTimeoutMs,
        MaxRestarts = MaxRestarts,
    };
}

/// <summary>
/// Persisted host configuration for optional local specialist inference helpers
/// (Sir semantic input router, Osiris closed-vocabulary systemic resolver, Porter tactical helper).
/// Stored strictly in user app-data outside base installs and <c>.rpak</c> bundles.
/// </summary>
public sealed class HelpersConfig
{
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "disabled";

    [JsonPropertyName("sir")]
    public HelpersRoleConfig Sir { get; set; } = new()
    {
        Enabled = false,
        Model = "sir",
        AutoExecuteThreshold = 0.85,
        ConfirmThreshold = 0.50,
    };

    [JsonPropertyName("osiris")]
    public HelpersRoleConfig Osiris { get; set; } = new()
    {
        Enabled = false,
        Model = "osiris",
        AutoExecuteThreshold = 0.80,
        ConfirmThreshold = 0.50,
    };

    [JsonPropertyName("porter")]
    public HelpersRoleConfig Porter { get; set; } = new()
    {
        Enabled = false,
        Model = "porter-speedy",
        AutoExecuteThreshold = 0.75,
        ConfirmThreshold = 0.50,
    };

    [JsonPropertyName("remote")]
    public RemoteInferenceConfig Remote { get; set; } = new();

    [JsonPropertyName("bundled")]
    public BundledSidecarConfig Bundled { get; set; } = new();

    [JsonPropertyName("osiris_audit_log")]
    public string? OsirisAuditLogPath { get; set; }

    [JsonIgnore]
    public HelpersMode ParsedMode => ParseMode(Mode);

    public static HelpersMode ParseMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "remote" => HelpersMode.Remote,
        "bundled" => HelpersMode.Bundled,
        _ => HelpersMode.Disabled,
    };

    public static string FormatMode(HelpersMode mode) => mode switch
    {
        HelpersMode.Remote => "remote",
        HelpersMode.Bundled => "bundled",
        _ => "disabled",
    };

    public static bool TryParseMode(string? raw, out HelpersMode mode)
    {
        switch ((raw ?? "").Trim().ToLowerInvariant())
        {
            case "disabled" or "off" or "none":
                mode = HelpersMode.Disabled;
                return true;
            case "remote":
                mode = HelpersMode.Remote;
                return true;
            case "bundled" or "local":
                mode = HelpersMode.Bundled;
                return true;
            default:
                mode = HelpersMode.Disabled;
                return false;
        }
    }

    public HelpersConfig Clone() => new()
    {
        Mode = Mode,
        Sir = Sir.Clone(),
        Osiris = Osiris.Clone(),
        Porter = Porter.Clone(),
        Remote = Remote.Clone(),
        Bundled = Bundled.Clone(),
        OsirisAuditLogPath = OsirisAuditLogPath,
    };

    public HelpersRoleConfig Role(string name) => name.Trim().ToLowerInvariant() switch
    {
        "sir" => Sir,
        "osiris" => Osiris,
        "porter" => Porter,
        _ => throw new ArgumentOutOfRangeException(nameof(name), $"Unknown helper role '{name}'. Expected sir, osiris, or porter."),
    };

    /// <summary>Validates config invariants and returns a list of actionable problems (empty when valid).</summary>
    public List<string> Validate()
    {
        List<string> errors = [];
        if (!TryParseMode(Mode, out HelpersMode parsed))
        {
            errors.Add($"mode '{Mode}' must be one of: disabled, remote, bundled.");
        }

        ValidateRole("sir", Sir, errors);
        ValidateRole("osiris", Osiris, errors);
        ValidateRole("porter", Porter, errors);

        if (parsed == HelpersMode.Remote)
        {
            if (string.IsNullOrWhiteSpace(Remote.BaseUrl)
                || !Uri.TryCreate(Remote.BaseUrl, UriKind.Absolute, out Uri? uri)
                || uri.Scheme is not ("http" or "https"))
            {
                errors.Add($"remote.base_url '{Remote.BaseUrl}' must be a valid http:// or https:// URL.");
            }

            if (Remote.TimeoutMs is < 100 or > 120_000)
            {
                errors.Add($"remote.timeout_ms ({Remote.TimeoutMs}) must be between 100 and 120000.");
            }
        }
        else if (parsed == HelpersMode.Bundled)
        {
            if (Bundled.ContextSize is < 512 or > 131_072)
            {
                errors.Add($"bundled.ctx_size ({Bundled.ContextSize}) must be between 512 and 131072.");
            }

            if (Bundled.StartupTimeoutMs is < 500 or > 120_000)
            {
                errors.Add($"bundled.startup_timeout_ms ({Bundled.StartupTimeoutMs}) must be between 500 and 120000.");
            }

            if (Bundled.MaxRestarts is < 0 or > 20)
            {
                errors.Add($"bundled.max_restarts ({Bundled.MaxRestarts}) must be between 0 and 20.");
            }
        }

        return errors;
    }

    private static void ValidateRole(string name, HelpersRoleConfig role, List<string> errors)
    {
        if (role.ConfirmThreshold is < 0.0 or > 1.0)
        {
            errors.Add($"{name}.confirm_threshold ({role.ConfirmThreshold}) must be between 0.0 and 1.0.");
        }

        if (role.AutoExecuteThreshold is < 0.0 or > 1.0)
        {
            errors.Add($"{name}.auto_execute_threshold ({role.AutoExecuteThreshold}) must be between 0.0 and 1.0.");
        }

        if (role.ConfirmThreshold > role.AutoExecuteThreshold)
        {
            errors.Add($"{name}.confirm_threshold ({role.ConfirmThreshold}) cannot exceed {name}.auto_execute_threshold ({role.AutoExecuteThreshold}).");
        }
    }
}

/// <summary>Loads and saves <see cref="HelpersConfig"/> in user app-data outside base installs and <c>.rpak</c> bundles.</summary>
public static class HelpersConfigStore
{
    public static string DefaultAppDataDir()
    {
        string? envDir = Environment.GetEnvironmentVariable("TALES_HELPERS_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return Path.GetFullPath(envDir);
        }

        string? xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdg))
        {
            return Path.Combine(xdg, "rusty-tales", "helpers");
        }

        if (OperatingSystem.IsWindows())
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
            {
                return Path.Combine(local, "rusty-tales", "helpers");
            }
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = ".";
        }

        return OperatingSystem.IsMacOS()
            ? Path.Combine(home, "Library", "Application Support", "rusty-tales", "helpers")
            : Path.Combine(home, ".local", "share", "rusty-tales", "helpers");
    }

    public static string DefaultConfigPath()
    {
        string? envConfig = Environment.GetEnvironmentVariable("TALES_HELPERS_CONFIG");
        return !string.IsNullOrWhiteSpace(envConfig)
            ? Path.GetFullPath(envConfig)
            : Path.Combine(DefaultAppDataDir(), "helpers.json");
    }

    public static string DefaultBinaryPath()
    {
        string exe = OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";
        return Path.Combine(DefaultAppDataDir(), "bin", exe);
    }

    public static string DefaultModelsDir() => Path.Combine(DefaultAppDataDir(), "models");

    public static string DefaultModelPath() => Path.Combine(DefaultModelsDir(), "tales-omni.gguf");

    public static string ResolveBinaryPath(HelpersConfig config) =>
        !string.IsNullOrWhiteSpace(config.Bundled.BinaryPath)
            ? Path.GetFullPath(config.Bundled.BinaryPath)
            : DefaultBinaryPath();

    public static string ResolveModelsDir(HelpersConfig config) =>
        !string.IsNullOrWhiteSpace(config.Bundled.ModelsDir)
            ? Path.GetFullPath(config.Bundled.ModelsDir)
            : DefaultModelsDir();

    public static string? ResolveModelPath(HelpersConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.Bundled.ModelPath))
        {
            return Path.GetFullPath(config.Bundled.ModelPath);
        }

        string fallback = Path.Combine(ResolveModelsDir(config), "tales-omni.gguf");
        return File.Exists(fallback) ? fallback : null;
    }

    public static HelpersConfig Load(string? path = null, Action<string>? onWarning = null)
    {
        string file = path ?? DefaultConfigPath();
        if (!File.Exists(file))
        {
            return new HelpersConfig();
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(file);
            HelpersConfig? loaded = JsonSerializer.Deserialize(bytes, InferenceJsonContext.Default.HelpersConfig);
            if (loaded is null)
            {
                return new HelpersConfig();
            }

            List<string> problems = loaded.Validate();
            if (problems.Count > 0)
            {
                onWarning?.Invoke($"Invalid helpers config at {file}: {string.Join("; ", problems)} (falling back to disabled).");
                return new HelpersConfig();
            }

            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            onWarning?.Invoke($"Could not read helpers config at {file}: {ex.Message} (falling back to disabled).");
            return new HelpersConfig();
        }
    }

    public static void Save(HelpersConfig config, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        List<string> problems = config.Validate();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Invalid helpers config: {string.Join("; ", problems)}");
        }

        string file = path ?? DefaultConfigPath();
        string? dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(config, InferenceJsonContext.Default.HelpersConfig);
        File.WriteAllText(file, json);
    }

    public static string SerializeConfig(HelpersConfig config) =>
        JsonSerializer.Serialize(config, InferenceJsonContext.Default.HelpersConfig);

    public static string SerializeStatus(HelpersStatus status) =>
        JsonSerializer.Serialize(status, InferenceJsonContext.Default.HelpersStatus);
}

/// <summary>Source-generated JSON context keeping <c>RustyTales.Inference</c> 100% NativeAOT and trim clean.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(HelpersConfig))]
[JsonSerializable(typeof(HelpersStatus))]
[JsonSerializable(typeof(ChatCompletionRequest))]
[JsonSerializable(typeof(ChatCompletionResponse))]
[JsonSerializable(typeof(ModelsListResponse))]
internal sealed partial class InferenceJsonContext : JsonSerializerContext
{
}
