using System.Text.Json;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Campaigns;

/// <summary>One extra rebindable gameplay control declared by a campaign module under <c>campaign.controls.extra</c>.</summary>
public sealed record ModuleExtraControl(
    string Id,
    string Label,
    string Category,
    string DefaultKey,
    string? Command,
    string? HoldInput,
    string? Description);

/// <summary>Resolved module control customization from <c>campaign.controls</c>: hidden standard IDs, force-shown standard IDs, and extra rebindable controls.</summary>
public sealed record ResolvedControlsConfig(
    IReadOnlyList<string> Hide,
    IReadOnlyList<string> Show,
    IReadOnlyList<ModuleExtraControl> Extra)
{
    public static ResolvedControlsConfig Empty { get; } = new([], [], []);
}

/// <summary>
/// Canonical catalog of standard rebindable control IDs and reader for <c>campaign.controls</c>.
/// </summary>
public static class ModuleControlsReader
{
    /// <summary>Standard control IDs recognized by the Options → Controls menu and <c>campaign.controls.hide</c> / <c>show</c>.</summary>
    public static IReadOnlySet<string> StandardControlIds { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "move_forward",
        "move_back",
        "strafe_left",
        "strafe_right",
        "turn_left",
        "turn_right",
        "turn_around",
        "look_up",
        "look_down",
        "sprint",
        "jump",
        "fly_up",
        "fly_down",
        "interact",
        "look",
        "primary_action",
        "mouselook",
        "pause_clock",
        "superhot_toggle",
        "pass_time",
        "cycle_member",
        "inventory",
        "spellbook",
        "character_sheet",
        "map",
        "workbench",
        "lead_1",
        "lead_2",
        "lead_3",
        "lead_4",
        "squad_follow",
        "squad_hold",
        "squad_engage",
        "squad_focus",
    };

    /// <summary>Reads <c>campaign.controls</c> from a validated campaign definition.</summary>
    public static ResolvedControlsConfig Read(Definition? campaign)
    {
        if (campaign is null
            || !campaign.Json.TryGetProperty("controls", out JsonElement controlsEl)
            || controlsEl.ValueKind != JsonValueKind.Object)
        {
            return ResolvedControlsConfig.Empty;
        }

        List<string> hide = [];
        if (controlsEl.TryGetProperty("hide", out JsonElement hideEl) && hideEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in hideEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    hide.Add(item.GetString()!.Trim());
                }
            }
        }

        List<string> show = [];
        if (controlsEl.TryGetProperty("show", out JsonElement showEl) && showEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in showEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    show.Add(item.GetString()!.Trim());
                }
            }
        }

        List<ModuleExtraControl> extra = [];
        if (controlsEl.TryGetProperty("extra", out JsonElement extraEl) && extraEl.ValueKind == JsonValueKind.Array)
        {
            HashSet<string> seen = new(StringComparer.Ordinal);
            foreach (JsonElement item in extraEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string id = item.GetProperty("id").GetString()!.Trim();
                if (id.Length == 0 || !seen.Add(id))
                {
                    continue;
                }

                string label = item.GetProperty("label").GetString()!.Trim();
                string category = item.TryGetProperty("category", out JsonElement catEl) && catEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(catEl.GetString())
                    ? catEl.GetString()!.Trim()
                    : "Module";
                string defaultKey = item.TryGetProperty("default_key", out JsonElement keyEl) && keyEl.ValueKind == JsonValueKind.String
                    ? keyEl.GetString()!.Trim()
                    : string.Empty;
                string? command = item.TryGetProperty("command", out JsonElement cmdEl) && cmdEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cmdEl.GetString())
                    ? cmdEl.GetString()!.Trim()
                    : null;
                string? holdInput = item.TryGetProperty("hold_input", out JsonElement holdEl) && holdEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(holdEl.GetString())
                    ? holdEl.GetString()!.Trim()
                    : null;
                string? description = item.TryGetProperty("description", out JsonElement descEl) && descEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(descEl.GetString())
                    ? descEl.GetString()!.Trim()
                    : null;

                extra.Add(new ModuleExtraControl(id, label, category, defaultKey, command, holdInput, description));
            }
        }

        return new ResolvedControlsConfig(hide, show, extra);
    }
}
