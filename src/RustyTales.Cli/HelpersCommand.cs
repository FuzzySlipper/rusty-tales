using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Inference;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales helpers</c>: configures, inspects, tests, and installs the optional local
/// specialist inference sidecar (Sir, Osiris, Porter). Disabled by default.
/// </summary>
internal static class HelpersCommand
{
    public const string Usage =
        "Usage:\n" +
        "  tales helpers status [--config <file>] [--no-probe] [--json]\n" +
        "  tales helpers enable [bundled|remote] [--url <url>] [--api-key <key>] [--binary <path>]\n" +
        "                       [--model <path>] [--models-preset <path>] [--sir] [--osiris] [--porter] [--all]\n" +
        "                       [--auto-threshold <0..1>] [--confirm-threshold <0..1>] [--config <file>] [--json]\n" +
        "  tales helpers disable [--config <file>] [--json]\n" +
        "  tales helpers test [--role sir|osiris|porter] [--input <text>] [--config <file>] [--json]\n" +
        "  tales helpers install [--binary-url <url> [--binary-sha256 <hex>]]\n" +
        "                        [--model-url <url> [--model-sha256 <hex>]] [--config <file>] [--json]";

    public static int Run(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0)
        {
            output.Line(Usage);
            return TalesCli.Ok;
        }

        string sub = args[0].ToLowerInvariant();
        IReadOnlyList<string> rest = args.Skip(1).ToList();
        return sub switch
        {
            "status" => RunStatus(rest, output, workingDirectory),
            "enable" => RunEnable(rest, output, workingDirectory),
            "disable" => RunDisable(rest, output, workingDirectory),
            "test" => RunTest(rest, output, workingDirectory),
            "install" => RunInstall(rest, output, workingDirectory),
            _ => output.UsageError($"Unknown helpers subcommand '{args[0]}'.\n{Usage}"),
        };
    }

    private static int RunStatus(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--config"], ["--no-probe"]);
        if (error is not null || parsed.Positionals.Count != 0)
        {
            return output.UsageError(error ?? Usage);
        }

        string configPath = ResolveConfigPath(parsed.Single("--config"), workingDirectory);
        using HelpersHost host = HelpersHost.LoadFromDisk(configPath);
        HelpersStatus status = host.GetStatusAsync(probeHealth: !parsed.Has("--no-probe")).GetAwaiter().GetResult();

        if (output.Json)
        {
            output.Line(HelpersConfigStore.SerializeStatus(status));
            return TalesCli.Ok;
        }

        output.Line($"Helpers mode: {status.Mode} (config: {status.ConfigPath})");
        if (status.BaseUrl is not null)
        {
            output.Line($"Endpoint: {status.BaseUrl} (healthy: {(status.Healthy ? "yes" : "no")})");
        }

        if (status.Mode == "bundled")
        {
            output.Line($"Binary: {status.SidecarBinary} ({(status.SidecarBinaryPresent ? "present" : "missing")})");
        }

        output.Line($"Roles: sir={(status.Sir.Enabled ? "on" : "off")} (auto>={status.Sir.AutoExecuteThreshold:0.00}, confirm>={status.Sir.ConfirmThreshold:0.00}), osiris={(status.Osiris.Enabled ? "on" : "off")}, porter={(status.Porter.Enabled ? "on" : "off")}");
        if (status.Models.Count > 0)
        {
            output.Line($"Models: {string.Join(", ", status.Models)}");
        }

        if (!string.IsNullOrWhiteSpace(status.Error))
        {
            output.Line($"Note: {status.Error}");
        }

        return TalesCli.Ok;
    }

    private static int RunEnable(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            ["--config", "--url", "--api-key", "--binary", "--model", "--models-preset", "--auto-threshold", "--confirm-threshold"],
            ["--sir", "--osiris", "--porter", "--all"]);
        if (error is not null || parsed.Positionals.Count > 1)
        {
            return output.UsageError(error ?? Usage);
        }

        string rawMode = parsed.Positionals.Count == 1 ? parsed.Positionals[0] : "bundled";
        if (!HelpersConfig.TryParseMode(rawMode, out HelpersMode mode) || mode == HelpersMode.Disabled)
        {
            return output.UsageError($"helpers enable expects 'bundled' or 'remote', but got '{rawMode}'.");
        }

        string configPath = ResolveConfigPath(parsed.Single("--config"), workingDirectory);
        HelpersConfig config = HelpersConfigStore.Load(configPath);
        config.Mode = HelpersConfig.FormatMode(mode);

        if (parsed.Single("--url") is string url)
        {
            config.Remote.BaseUrl = url;
        }

        if (parsed.Single("--api-key") is string apiKey)
        {
            config.Remote.ApiKey = apiKey;
        }

        if (parsed.Single("--binary") is string binary)
        {
            config.Bundled.BinaryPath = Path.GetFullPath(binary, workingDirectory);
        }

        if (parsed.Single("--model") is string modelPath)
        {
            config.Bundled.ModelPath = Path.GetFullPath(modelPath, workingDirectory);
        }

        if (parsed.Single("--models-preset") is string presetPath)
        {
            config.Bundled.ModelsPresetPath = Path.GetFullPath(presetPath, workingDirectory);
        }

        if (parsed.Single("--auto-threshold") is string autoText)
        {
            if (!double.TryParse(autoText, NumberStyles.Float, CultureInfo.InvariantCulture, out double autoVal))
            {
                return output.UsageError($"--auto-threshold must be a number between 0 and 1, got '{autoText}'.");
            }

            config.Sir.AutoExecuteThreshold = autoVal;
        }

        if (parsed.Single("--confirm-threshold") is string confText)
        {
            if (!double.TryParse(confText, NumberStyles.Float, CultureInfo.InvariantCulture, out double confVal))
            {
                return output.UsageError($"--confirm-threshold must be a number between 0 and 1, got '{confText}'.");
            }

            config.Sir.ConfirmThreshold = confVal;
        }

        bool explicitRoles = parsed.Has("--sir") || parsed.Has("--osiris") || parsed.Has("--porter") || parsed.Has("--all");
        if (parsed.Has("--all"))
        {
            config.Sir.Enabled = true;
            config.Osiris.Enabled = true;
            config.Porter.Enabled = true;
        }
        else if (explicitRoles)
        {
            if (parsed.Has("--sir"))
            {
                config.Sir.Enabled = true;
            }

            if (parsed.Has("--osiris"))
            {
                config.Osiris.Enabled = true;
            }

            if (parsed.Has("--porter"))
            {
                config.Porter.Enabled = true;
            }
        }
        else if (!config.Sir.Enabled && !config.Osiris.Enabled && !config.Porter.Enabled)
        {
            // Enabling helpers without an explicit role flag enables Sir by default so input routing works immediately.
            config.Sir.Enabled = true;
        }

        List<string> problems = config.Validate();
        if (problems.Count > 0)
        {
            return output.UsageError(string.Join(" ", problems));
        }

        HelpersConfigStore.Save(config, configPath);

        if (output.Json)
        {
            JsonObject response = new()
            {
                ["ok"] = true,
                ["configPath"] = configPath,
                ["config"] = JsonNode.Parse(HelpersConfigStore.SerializeConfig(config)),
            };
            output.Line(response.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return TalesCli.Ok;
        }

        output.Line($"Enabled helpers ({config.Mode}) at {configPath}.");
        output.Line($"Roles: sir={(config.Sir.Enabled ? "on" : "off")}, osiris={(config.Osiris.Enabled ? "on" : "off")}, porter={(config.Porter.Enabled ? "on" : "off")}");
        return TalesCli.Ok;
    }

    private static int RunDisable(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--config"], []);
        if (error is not null || parsed.Positionals.Count != 0)
        {
            return output.UsageError(error ?? Usage);
        }

        string configPath = ResolveConfigPath(parsed.Single("--config"), workingDirectory);
        HelpersConfig config = HelpersConfigStore.Load(configPath);
        config.Mode = "disabled";
        HelpersConfigStore.Save(config, configPath);

        if (output.Json)
        {
            JsonObject response = new()
            {
                ["ok"] = true,
                ["mode"] = "disabled",
                ["configPath"] = configPath,
            };
            output.Line(response.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return TalesCli.Ok;
        }

        output.Line($"Disabled helpers in {configPath}.");
        return TalesCli.Ok;
    }

    private static int RunTest(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--config", "--role", "--input"], []);
        if (error is not null || parsed.Positionals.Count != 0)
        {
            return output.UsageError(error ?? Usage);
        }

        string configPath = ResolveConfigPath(parsed.Single("--config"), workingDirectory);
        using HelpersHost host = HelpersHost.LoadFromDisk(configPath);
        if (!host.IsEnabled)
        {
            if (output.Json)
            {
                output.Line(new JsonObject
                {
                    ["ok"] = false,
                    ["mode"] = "disabled",
                    ["error"] = "Helpers are disabled. Run `tales helpers enable remote --url <url>` or `tales helpers enable bundled` first.",
                }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                output.Line("Helpers are disabled. Run `tales helpers enable remote --url <url>` or `tales helpers enable bundled` first.");
            }

            return TalesCli.Invalid;
        }

        LocalInferenceClient? client = host.EnsureClientAsync().GetAwaiter().GetResult();
        if (client is null)
        {
            string err = host.LastError ?? "Could not connect to helpers endpoint.";
            if (output.Json)
            {
                output.Line(new JsonObject { ["ok"] = false, ["error"] = err }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                output.Line($"Helpers test failed: {err}");
            }

            return TalesCli.Invalid;
        }

        InferenceHealth health = client.CheckHealthAsync().GetAwaiter().GetResult();
        string role = (parsed.Single("--role") ?? "sir").Trim().ToLowerInvariant();
        string sampleInput = parsed.Single("--input") ?? "head north";

        JsonObject json = new()
        {
            ["ok"] = health.Healthy,
            ["baseUrl"] = health.BaseUrl,
            ["latencyMs"] = health.LatencyMs,
            ["models"] = new JsonArray(health.Models.Select(m => (JsonNode)m).ToArray()),
            ["role"] = role,
        };

        if (!health.Healthy)
        {
            json["error"] = health.Error;
            if (output.Json)
            {
                output.Line(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                output.Line($"Helpers endpoint {health.BaseUrl} unhealthy: {health.Error}");
            }

            return TalesCli.Invalid;
        }

        if (role == "sir")
        {
            HelpersRoleConfig cfg = host.Config.Sir;
            cfg.Enabled = true;
            SirContext ctx = new(
                Mode: "exploration",
                Area: "Test Room",
                Location: "(1,1) facing north",
                ValidCommands: ["north", "east", "south", "west", "forward", "look", "search", "status"],
                Targets: [],
                Exits: ["north", "east"],
                RecentText: []);
            SirDecision decision = SpecialistRouter.RouteSirAsync(client, cfg, sampleInput, ctx).GetAwaiter().GetResult();
            json["input"] = sampleInput;
            json["outcome"] = decision.Outcome.ToString().ToLowerInvariant();
            json["command"] = decision.CanonicalCommand;
            if (decision.Commands is { Count: > 0 })
            {
                JsonArray cmdsArr = [];
                foreach (string c in decision.Commands)
                {
                    cmdsArr.Add(c);
                }

                json["commands"] = cmdsArr;
            }

            if (!string.IsNullOrWhiteSpace(decision.ClarificationMessage))
            {
                json["clarify"] = decision.ClarificationMessage;
            }

            if (decision.UnmappedIntent is { } unmapped)
            {
                json["unmapped_intent"] = new JsonObject
                {
                    ["verb"] = unmapped.Verb,
                    ["item"] = unmapped.Item,
                    ["target"] = unmapped.Target,
                    ["reason"] = unmapped.Reason,
                };
            }

            json["confidence"] = decision.Confidence;
            json["raw"] = decision.RawOutput;
            json["error"] = decision.Error;

            if (output.Json)
            {
                output.Line(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                output.Line($"Endpoint healthy ({health.BaseUrl}, {health.LatencyMs}ms, {health.Models.Count} model(s)).");
                string detail = decision.Outcome switch
                {
                    SirOutcome.Clarify => $"'{decision.ClarificationMessage}'",
                    SirOutcome.UnmappedIntent => $"verb={decision.UnmappedIntent?.Verb} ({decision.UnmappedIntent?.Reason})",
                    _ => $"'{(decision.Commands is { Count: > 0 } ? string.Join(" ; ", decision.Commands) : decision.CanonicalCommand ?? "NONE")}'",
                };
                output.Line($"Sir('{sampleInput}') -> {decision.Outcome} {detail} (confidence {decision.Confidence:P0})");
            }

            return TalesCli.Ok;
        }

        if (role == "osiris")
        {
            HelpersRoleConfig cfg = host.Config.Osiris;
            cfg.Enabled = true;
            OsirisRequest req = new("pour", "water", "torch", ["extinguish", "ignite", "wet", "none"]);
            OsirisDecision decision = SpecialistRouter.ResolveOsirisAsync(client, cfg, req).GetAwaiter().GetResult();
            json["matched"] = decision.Matched;
            json["outcome"] = decision.Outcome;
            json["confidence"] = decision.Confidence;
            json["raw"] = decision.RawOutput;
            json["error"] = decision.Error;
            if (output.Json)
            {
                output.Line(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                output.Line($"Endpoint healthy ({health.BaseUrl}, {health.LatencyMs}ms).");
                output.Line($"Osiris(pour water on torch) -> {(decision.Matched ? decision.Outcome : "NONE")} (confidence {decision.Confidence:P0})");
            }

            return TalesCli.Ok;
        }

        if (role == "porter")
        {
            HelpersRoleConfig cfg = host.Config.Porter;
            cfg.Enabled = true;
            PorterRequest req = new("Fighter", "Goblin adjacent at (2,1)", ["attack goblin", "guard", "end"]);
            PorterDecision decision = SpecialistRouter.SuggestPorterAsync(client, cfg, req).GetAwaiter().GetResult();
            json["hasSuggestion"] = decision.HasSuggestion;
            json["action"] = decision.Action;
            json["confidence"] = decision.Confidence;
            json["raw"] = decision.RawOutput;
            json["error"] = decision.Error;
            if (output.Json)
            {
                output.Line(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                output.Line($"Endpoint healthy ({health.BaseUrl}, {health.LatencyMs}ms).");
                output.Line($"Porter(Fighter) -> {(decision.HasSuggestion ? decision.Action : "NONE")} (confidence {decision.Confidence:P0})");
            }

            return TalesCli.Ok;
        }

        return output.UsageError($"Unknown role '{role}'. Expected sir, osiris, or porter.");
    }

    private static int RunInstall(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            ["--config", "--binary-url", "--binary-sha256", "--model-url", "--model-sha256"],
            []);
        if (error is not null || parsed.Positionals.Count != 0)
        {
            return output.UsageError(error ?? Usage);
        }

        string configPath = ResolveConfigPath(parsed.Single("--config"), workingDirectory);
        HelpersConfig config = HelpersConfigStore.Load(configPath);
        string? binaryUrl = parsed.Single("--binary-url") ?? config.Bundled.BinaryUrl;
        string? binarySha = parsed.Single("--binary-sha256") ?? config.Bundled.BinarySha256;
        string? modelUrl = parsed.Single("--model-url") ?? config.Bundled.ModelUrl;
        string? modelSha = parsed.Single("--model-sha256") ?? config.Bundled.ModelSha256;

        if (string.IsNullOrWhiteSpace(binaryUrl) && string.IsNullOrWhiteSpace(modelUrl))
        {
            return output.UsageError(
                "Specify --binary-url and/or --model-url (or configure bundled.binary_url / bundled.model_url in helpers.json). " +
                $"Downloads are stored in user app-data ({HelpersConfigStore.DefaultAppDataDir()}), outside .rpak bundles.");
        }

        JsonArray results = [];
        bool allOk = true;

        if (!string.IsNullOrWhiteSpace(binaryUrl))
        {
            string dest = HelpersConfigStore.ResolveBinaryPath(config);
            SidecarInstallResult res = SidecarInstaller.DownloadVerifiedAsync(binaryUrl, dest, binarySha, markExecutable: true)
                .GetAwaiter().GetResult();
            allOk &= res.Ok;
            results.Add(new JsonObject
            {
                ["kind"] = "binary",
                ["ok"] = res.Ok,
                ["path"] = res.DestinationPath,
                ["sha256"] = res.Sha256,
                ["bytes"] = res.BytesWritten,
                ["alreadyPresent"] = res.AlreadyPresent,
                ["error"] = res.Error,
            });
            if (res.Ok)
            {
                config.Bundled.BinaryPath = res.DestinationPath;
                config.Bundled.BinaryUrl = binaryUrl;
                if (!string.IsNullOrWhiteSpace(res.Sha256))
                {
                    config.Bundled.BinarySha256 = res.Sha256;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(modelUrl))
        {
            string dest = !string.IsNullOrWhiteSpace(config.Bundled.ModelPath)
                ? Path.GetFullPath(config.Bundled.ModelPath)
                : HelpersConfigStore.DefaultModelPath();
            SidecarInstallResult res = SidecarInstaller.DownloadVerifiedAsync(modelUrl, dest, modelSha, markExecutable: false)
                .GetAwaiter().GetResult();
            allOk &= res.Ok;
            results.Add(new JsonObject
            {
                ["kind"] = "model",
                ["ok"] = res.Ok,
                ["path"] = res.DestinationPath,
                ["sha256"] = res.Sha256,
                ["bytes"] = res.BytesWritten,
                ["alreadyPresent"] = res.AlreadyPresent,
                ["error"] = res.Error,
            });
            if (res.Ok)
            {
                config.Bundled.ModelPath = res.DestinationPath;
                config.Bundled.ModelUrl = modelUrl;
                if (!string.IsNullOrWhiteSpace(res.Sha256))
                {
                    config.Bundled.ModelSha256 = res.Sha256;
                }
            }
        }

        if (allOk)
        {
            HelpersConfigStore.Save(config, configPath);
        }

        if (output.Json)
        {
            output.Line(new JsonObject
            {
                ["ok"] = allOk,
                ["configPath"] = configPath,
                ["items"] = results,
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            foreach (JsonNode? item in results)
            {
                JsonObject obj = item!.AsObject();
                bool ok = obj["ok"]!.GetValue<bool>();
                string kind = obj["kind"]!.GetValue<string>();
                string path = obj["path"]!.GetValue<string>();
                if (ok)
                {
                    output.Line($"Installed {kind}: {path} (sha256: {obj["sha256"]})");
                }
                else
                {
                    output.Line($"Failed to install {kind}: {obj["error"]}");
                }
            }
        }

        return allOk ? TalesCli.Ok : TalesCli.Invalid;
    }

    private static string ResolveConfigPath(string? explicitPath, string workingDirectory) =>
        !string.IsNullOrWhiteSpace(explicitPath)
            ? Path.GetFullPath(explicitPath, workingDirectory)
            : HelpersConfigStore.DefaultConfigPath();
}
