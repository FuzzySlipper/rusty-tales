using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>One declarative pre-game option in <c>campaign.title_screen.new_game.options</c>.</summary>
public sealed record NewGameOption(
    string Id,
    string Label,
    string? Description,
    string Kind,
    Value Default,
    double? Min,
    double? Max,
    double? Step,
    IReadOnlyList<ModuleOptionChoice> Choices,
    string? Variable,
    string? ScriptState,
    string? Command);

/// <summary>One direct top-level mode launch button in <c>campaign.title_screen.quick_starts</c>.</summary>
public sealed record TitleQuickStart(
    string Id,
    string Label,
    string? Description,
    bool Primary,
    string? PartyMode,
    IReadOnlyDictionary<string, Value> Options);

/// <summary>Declarative New Game setup configuration on <c>campaign.title_screen.new_game</c>.</summary>
public sealed record NewGameSetupConfig(
    string Title,
    bool AllowSeed,
    IReadOnlyList<NewGameOption> Options);

/// <summary>Resolved module-owned campaign title screen configuration (<c>campaign.title_screen</c>).</summary>
public sealed record CampaignTitleScreenConfig(
    string Title,
    string? Subtitle,
    string? Tagline,
    string? Credits,
    string Layout,
    string PartyMode,
    bool HasStartingParty,
    Definition? BackdropAsset,
    Definition? LogoAsset,
    Definition? MusicAsset,
    IReadOnlyDictionary<string, string> Labels,
    IReadOnlySet<string> Hide,
    NewGameSetupConfig NewGame,
    IReadOnlyList<TitleQuickStart> QuickStarts);

/// <summary>Reads, validates, and applies <c>campaign.title_screen</c> and its New Game options.</summary>
public static class CampaignTitleScreen
{
    public static IReadOnlySet<string> HideableItems { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "continue", "new_game", "load_game", "options", "credits", "back",
    };

    public static IReadOnlyList<string> Layouts { get; } = ["center", "left", "bottom"];

    public static IReadOnlyList<string> PartyModes { get; } = ["standard", "skip", "choice"];

    public static IReadOnlyList<string> OptionKinds { get; } = ["toggle", "select", "range", "text"];

    public static bool HasTitleScreen(Definition? campaign) =>
        campaign is not null
        && campaign.Json.TryGetProperty("title_screen", out JsonElement ts)
        && ts.ValueKind == JsonValueKind.Object;

    public static CampaignTitleScreenConfig? Read(RuleSet rules, Definition? campaign)
    {
        if (campaign is null
            || !campaign.Json.TryGetProperty("title_screen", out JsonElement ts)
            || ts.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        bool hasStartingParty = campaign.Json.TryGetProperty("starting_party", out _);
        bool isPartyFree = Domains.PartyDomain.SizeOf(campaign).Max == 0;
        string title = OptionalText(ts, "title") ?? campaign.Name;
        string? subtitle = OptionalText(ts, "subtitle");
        string? tagline = OptionalText(ts, "tagline");
        string? credits = OptionalText(ts, "credits");
        string layout = OptionalText(ts, "layout") ?? "center";
        string partyMode = OptionalText(ts, "party_mode") ?? ((hasStartingParty || isPartyFree) ? "skip" : "standard");

        Definition? backdrop = ts.TryGetProperty("backdrop", out _) ? rules.Reference(campaign, "$.title_screen.backdrop") : null;
        Definition? logo = ts.TryGetProperty("logo", out _) ? rules.Reference(campaign, "$.title_screen.logo") : null;
        Definition? music = ts.TryGetProperty("music", out _) ? rules.Reference(campaign, "$.title_screen.music") : null;

        Dictionary<string, string> labels = new(StringComparer.Ordinal);
        if (ts.TryGetProperty("labels", out JsonElement labelsEl) && labelsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in labelsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                {
                    labels[prop.Name] = prop.Value.GetString()!;
                }
            }
        }

        HashSet<string> hide = new(StringComparer.Ordinal);
        if (ts.TryGetProperty("hide", out JsonElement hideEl) && hideEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in hideEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    hide.Add(item.GetString()!.Trim());
                }
            }
        }

        string newGameTitle = "New Game";
        bool allowSeed = false;
        List<NewGameOption> options = [];
        if (ts.TryGetProperty("new_game", out JsonElement ngEl) && ngEl.ValueKind == JsonValueKind.Object)
        {
            newGameTitle = OptionalText(ngEl, "title") ?? "New Game";
            allowSeed = ngEl.TryGetProperty("allow_seed", out JsonElement seedEl) && seedEl.ValueKind == JsonValueKind.True;
            if (ngEl.TryGetProperty("options", out JsonElement optEl) && optEl.ValueKind == JsonValueKind.Array)
            {
                HashSet<string> seen = new(StringComparer.Ordinal);
                int idx = 0;
                foreach (JsonElement entry in optEl.EnumerateArray())
                {
                    if (ParseOption(entry, $"$.title_screen.new_game.options[{idx++}]", seen, null) is NewGameOption parsed)
                    {
                        options.Add(parsed);
                    }
                }
            }
        }

        List<TitleQuickStart> quickStarts = [];
        if (ts.TryGetProperty("quick_starts", out JsonElement qsEl) && qsEl.ValueKind == JsonValueKind.Array)
        {
            HashSet<string> seenQs = new(StringComparer.Ordinal);
            int idx = 0;
            foreach (JsonElement entry in qsEl.EnumerateArray())
            {
                if (ParseQuickStart(entry, $"$.title_screen.quick_starts[{idx++}]", seenQs, null) is TitleQuickStart parsed)
                {
                    quickStarts.Add(parsed);
                }
            }
        }

        return new CampaignTitleScreenConfig(
            title,
            subtitle,
            tagline,
            credits,
            layout,
            partyMode,
            hasStartingParty,
            backdrop,
            logo,
            music,
            labels,
            hide,
            new NewGameSetupConfig(newGameTitle, allowSeed, options),
            quickStarts);
    }

    internal static TitleQuickStart? ParseQuickStart(
        JsonElement item,
        string path,
        HashSet<string> seen,
        Action<string, string>? reportError)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            reportError?.Invoke(path, "Each quick_starts entry must be an object.");
            return null;
        }

        string id = item.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()!.Trim()
            : "";
        if (id.Length == 0)
        {
            reportError?.Invoke($"{path}.id", "quick_starts id must not be blank.");
            return null;
        }

        if (!seen.Add(id))
        {
            reportError?.Invoke($"{path}.id", $"Duplicate quick_starts id '{id}'.");
            return null;
        }

        string label = item.TryGetProperty("label", out JsonElement labelEl) && labelEl.ValueKind == JsonValueKind.String
            ? labelEl.GetString()!.Trim()
            : "";
        if (label.Length == 0)
        {
            reportError?.Invoke($"{path}.label", "quick_starts label must not be blank.");
            return null;
        }

        string? description = OptionalText(item, "description");
        bool primary = item.TryGetProperty("primary", out JsonElement primEl) && primEl.ValueKind == JsonValueKind.True;
        string? partyMode = OptionalText(item, "party_mode");
        Dictionary<string, Value> opts = new(StringComparer.Ordinal);
        if (item.TryGetProperty("options", out JsonElement optsEl) && optsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in optsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.True)
                {
                    opts[prop.Name] = Value.Of(true);
                }
                else if (prop.Value.ValueKind == JsonValueKind.False)
                {
                    opts[prop.Name] = Value.Of(false);
                }
                else if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out decimal dec))
                {
                    opts[prop.Name] = Value.Of(dec);
                }
                else if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    opts[prop.Name] = Value.Of(prop.Value.GetString()!);
                }
            }
        }

        return new TitleQuickStart(id, label, description, primary, partyMode, opts);
    }

    internal static NewGameOption? ParseOption(
        JsonElement item,
        string path,
        HashSet<string> seen,
        Action<string, string>? reportError)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            reportError?.Invoke(path, "Each new_game option must be an object.");
            return null;
        }

        string id = item.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()!.Trim()
            : "";
        if (id.Length == 0)
        {
            reportError?.Invoke($"{path}.id", "New game option id must not be blank.");
            return null;
        }

        if (!seen.Add(id))
        {
            reportError?.Invoke($"{path}.id", $"Duplicate new_game option id '{id}'.");
            return null;
        }

        string label = item.TryGetProperty("label", out JsonElement labelEl) && labelEl.ValueKind == JsonValueKind.String
            ? labelEl.GetString()!.Trim()
            : id;
        string? description = OptionalText(item, "description");
        string kind = item.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String
            ? kindEl.GetString()!.Trim()
            : "";
        if (!OptionKinds.Contains(kind))
        {
            reportError?.Invoke($"{path}.kind", $"Unknown new_game option kind '{kind}'; use toggle, select, range, or text.");
            return null;
        }

        List<ModuleOptionChoice> choices = [];
        double? min = null;
        double? max = null;
        double? step = null;
        if (kind == "select")
        {
            if (!item.TryGetProperty("choices", out JsonElement choicesEl) || choicesEl.ValueKind != JsonValueKind.Array || choicesEl.GetArrayLength() == 0)
            {
                reportError?.Invoke($"{path}.choices", $"Select new_game option '{id}' must declare at least one choice.");
                return null;
            }

            foreach (JsonElement choice in choicesEl.EnumerateArray())
            {
                string val = choice.GetProperty("value").GetString()!;
                string lbl = choice.GetProperty("label").GetString()!;
                choices.Add(new ModuleOptionChoice(val, lbl));
            }
        }
        else if (kind == "range")
        {
            if (!item.TryGetProperty("min", out JsonElement minEl) || !item.TryGetProperty("max", out JsonElement maxEl))
            {
                reportError?.Invoke(path, $"Range new_game option '{id}' must specify min and max.");
                return null;
            }

            min = minEl.GetDouble();
            max = maxEl.GetDouble();
            if (min >= max)
            {
                reportError?.Invoke($"{path}.max", $"Range new_game option '{id}' requires min < max.");
                return null;
            }

            if (item.TryGetProperty("step", out JsonElement stepEl))
            {
                step = stepEl.GetDouble();
                if (step <= 0)
                {
                    reportError?.Invoke($"{path}.step", $"Range new_game option '{id}' requires step > 0.");
                    return null;
                }
            }
        }

        if (!item.TryGetProperty("default", out JsonElement defEl))
        {
            reportError?.Invoke($"{path}.default", $"New game option '{id}' must specify a default value.");
            return null;
        }

        Value defaultVal;
        switch (kind)
        {
            case "toggle":
                if (defEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    reportError?.Invoke($"{path}.default", $"Toggle new_game option '{id}' requires a boolean default.");
                    return null;
                }

                defaultVal = Value.Of(defEl.GetBoolean());
                break;
            case "select":
                if (defEl.ValueKind != JsonValueKind.String || !choices.Any(c => string.Equals(c.Value, defEl.GetString(), StringComparison.Ordinal)))
                {
                    reportError?.Invoke($"{path}.default", $"Select new_game option '{id}' default must match one of its choices.");
                    return null;
                }

                defaultVal = Value.Of(defEl.GetString()!);
                break;
            case "range":
                if (defEl.ValueKind != JsonValueKind.Number)
                {
                    reportError?.Invoke($"{path}.default", $"Range new_game option '{id}' requires a numeric default.");
                    return null;
                }

                double d = defEl.GetDouble();
                if (d < min || d > max)
                {
                    reportError?.Invoke($"{path}.default", $"Range new_game option '{id}' default {d} is outside [{min}, {max}].");
                    return null;
                }

                defaultVal = Value.Of(Convert.ToDecimal(d, CultureInfo.InvariantCulture));
                break;
            default: // text
                if (defEl.ValueKind != JsonValueKind.String)
                {
                    reportError?.Invoke($"{path}.default", $"Text new_game option '{id}' requires a string default.");
                    return null;
                }

                defaultVal = Value.Of(defEl.GetString()!);
                break;
        }

        return new NewGameOption(
            id,
            label,
            description,
            kind,
            defaultVal,
            min,
            max,
            step,
            choices,
            OptionalText(item, "variable"),
            OptionalText(item, "script_state"),
            OptionalText(item, "command"));
    }

    /// <summary>Coerces a raw JSON value (or string CLI override) to match <paramref name="option"/>.</summary>
    public static bool TryCoerceValue(NewGameOption option, JsonNode? raw, out Value value)
    {
        value = option.Default;
        if (raw is not JsonValue jv)
        {
            return false;
        }

        switch (option.Kind)
        {
            case "toggle":
                if (jv.TryGetValue(out bool b))
                {
                    value = Value.Of(b);
                    return true;
                }

                if (jv.TryGetValue(out string? bs) && bool.TryParse(bs, out bool parsedBool))
                {
                    value = Value.Of(parsedBool);
                    return true;
                }

                return false;
            case "select":
                if (jv.TryGetValue(out string? s) && option.Choices.Any(c => string.Equals(c.Value, s, StringComparison.Ordinal)))
                {
                    value = Value.Of(s);
                    return true;
                }

                return false;
            case "range":
                double num;
                if (jv.TryGetValue(out double d))
                {
                    num = d;
                }
                else if (jv.TryGetValue(out string? ns) && double.TryParse(ns, CultureInfo.InvariantCulture, out double parsedNum))
                {
                    num = parsedNum;
                }
                else
                {
                    return false;
                }

                if (double.IsNaN(num) || double.IsInfinity(num))
                {
                    return false;
                }

                if (option.Min is double min) num = Math.Max(min, num);
                if (option.Max is double max) num = Math.Min(max, num);
                value = Value.Of(Convert.ToDecimal(num, CultureInfo.InvariantCulture));
                return true;
            case "text":
                if (jv.TryGetValue(out string? t))
                {
                    value = Value.Of(t);
                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Applies every declared <c>title_screen.new_game.options</c> (using player overrides or defaults)
    /// to campaign variables and script state BEFORE <c>Runner.Begin</c> runs <c>campaign.intro</c>.
    /// </summary>
    public static void ApplyNewGameState(
        CampaignRunner runner,
        IReadOnlyDictionary<string, JsonNode?>? overrides)
    {
        if (Read(runner.Rules, runner.State.Campaign) is not CampaignTitleScreenConfig config
            || config.NewGame.Options.Count == 0)
        {
            return;
        }

        string ownerModule = runner.State.Campaign.Module;
        foreach (NewGameOption option in config.NewGame.Options)
        {
            Value resolved = option.Default;
            if (overrides is not null
                && overrides.TryGetValue(option.Id, out JsonNode? raw)
                && TryCoerceValue(option, raw, out Value coerced))
            {
                resolved = coerced;
            }

            if (option.Variable is string variableId)
            {
                Definition? varDef = runner.Rules.Find(DefinitionTypes.Variable, variableId, out _)
                    ?? runner.Rules.Find(DefinitionTypes.Variable, $"{ownerModule}:{variableId}", out _);
                if (varDef is not null && IsCampaignScope(varDef))
                {
                    runner.State.Variables[varDef.Id] = resolved;
                }
            }

            if (option.ScriptState is string fieldName)
            {
                RustyTales.Sdk.Scripts.ScriptState scripts = runner.State.Domains.Get(RustyTales.Sdk.Scripts.ScriptsSection.Instance);
                scripts.Of(ownerModule).Fields[fieldName] = RustyTales.Kernel.Scripts.ScriptSchema.FromScalar(resolved);
            }
        }
    }

    /// <summary>Dispatches optional <c>command</c> templates for New Game options right after <c>Runner.Begin</c>.</summary>
    public static void ApplyNewGameCommands(
        CampaignRunner runner,
        IReadOnlyDictionary<string, JsonNode?>? overrides,
        ITalesRandom rng,
        List<PlayFact> facts)
    {
        if (Read(runner.Rules, runner.State.Campaign) is not CampaignTitleScreenConfig config
            || config.NewGame.Options.Count == 0)
        {
            return;
        }

        foreach (NewGameOption option in config.NewGame.Options)
        {
            if (string.IsNullOrWhiteSpace(option.Command))
            {
                continue;
            }

            Value resolved = option.Default;
            if (overrides is not null
                && overrides.TryGetValue(option.Id, out JsonNode? raw)
                && TryCoerceValue(option, raw, out Value coerced))
            {
                resolved = coerced;
            }

            string formatted = resolved.Type switch
            {
                ExprType.Boolean => resolved.Boolean ? "true" : "false",
                ExprType.Number => resolved.Number.ToString(CultureInfo.InvariantCulture),
                _ => resolved.Text,
            };
            string cmd = option.Command.Replace("{value}", formatted, StringComparison.Ordinal).Trim();
            if (cmd.Length > 0)
            {
                facts.AddRange(runner.Execute(cmd, rng));
            }
        }
    }

    public static JsonNode ValueToJsonNode(Value value) => value.Type switch
    {
        ExprType.Boolean => JsonValue.Create(value.Boolean)!,
        ExprType.Number => JsonValue.Create((double)value.Number)!,
        _ => JsonValue.Create(value.Text)!,
    };

    public static bool IsCampaignScope(Definition variable) =>
        !variable.Json.TryGetProperty("scope", out JsonElement scopeEl)
        || scopeEl.ValueKind != JsonValueKind.String
        || string.Equals(scopeEl.GetString(), "campaign", StringComparison.Ordinal);

    private static string? OptionalText(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;
}
