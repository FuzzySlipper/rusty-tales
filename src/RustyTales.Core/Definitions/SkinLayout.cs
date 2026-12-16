namespace RustyTales.Core.Definitions;

/// <summary>One proportion of the Game's panel layout a skin or the player may set.</summary>
public sealed record SkinLayoutPart(string Name, string Label, double Minimum, double Maximum, double Default, string Description);

/// <summary>
/// The proportions of the Game's panels: how much room the log, the side
/// column, text, controls and portraits get, and at which window shapes the
/// arrangement changes. A skin may give its own; the player may override them.
/// These are presentation settings, not game rules.
/// </summary>
public static class SkinLayout
{
    /// <summary>Named UI layout presets a skin may select.</summary>
    public static IReadOnlyList<string> Presets { get; } = ["classic", "full_viewport", "widescreen_bar", "fps_bar"];

    /// <summary>Right-column stacking orders for <c>widescreen_bar</c>.</summary>
    public static IReadOnlyList<string> RightStacks { get; } = ["status_top", "status_bottom", "map_bottom_right"];

    /// <summary>Horizontal side for the minimap relative to controls in <c>widescreen_bar</c>.</summary>
    public static IReadOnlyList<string> RightMapSides { get; } = ["left", "right"];

    /// <summary>Resolves the active layout preset (<c>"classic"</c>, <c>"full_viewport"</c>, <c>"widescreen_bar"</c>, or <c>"fps_bar"</c>) from a skin definition.</summary>
    public static string ResolvePreset(Definition? skin)
    {
        if (skin is null || !skin.Json.TryGetProperty("layout", out System.Text.Json.JsonElement layout))
        {
            return "classic";
        }

        if (layout.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            return layout.GetString() ?? "classic";
        }

        if (layout.ValueKind == System.Text.Json.JsonValueKind.Object
            && layout.TryGetProperty("preset", out System.Text.Json.JsonElement presetEl)
            && presetEl.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            return presetEl.GetString() ?? "classic";
        }

        return "classic";
    }

    /// <summary>Resolves the right-column stacking order (<c>"status_top"</c>, <c>"status_bottom"</c>, or <c>"map_bottom_right"</c>) for <c>widescreen_bar</c> from a skin definition.</summary>
    public static string ResolveRightStack(Definition? skin)
    {
        if (skin is not null
            && skin.Json.TryGetProperty("layout", out System.Text.Json.JsonElement layout)
            && layout.ValueKind == System.Text.Json.JsonValueKind.Object
            && layout.TryGetProperty("right_stack", out System.Text.Json.JsonElement stackEl)
            && stackEl.ValueKind == System.Text.Json.JsonValueKind.String
            && stackEl.GetString() is string stack
            && RightStacks.Contains(stack))
        {
            return stack;
        }

        return "status_top";
    }

    /// <summary>Resolves the minimap side relative to controls (<c>"left"</c> or <c>"right"</c>) in <c>widescreen_bar</c>.</summary>
    public static string ResolveRightMapSide(Definition? skin)
    {
        if (skin is not null
            && skin.Json.TryGetProperty("layout", out System.Text.Json.JsonElement layout)
            && layout.ValueKind == System.Text.Json.JsonValueKind.Object
            && layout.TryGetProperty("right_map_side", out System.Text.Json.JsonElement sideEl)
            && sideEl.ValueKind == System.Text.Json.JsonValueKind.String
            && sideEl.GetString() is string side
            && RightMapSides.Contains(side))
        {
            return side;
        }

        return "left";
    }

    /// <summary>Resolves an optional boolean visibility flag on <c>skin.layout</c> (defaults to <paramref name="fallback"/>).</summary>
    public static bool ResolveLayoutBool(Definition? skin, string field, bool fallback = true)
    {
        if (skin is not null
            && skin.Json.TryGetProperty("layout", out System.Text.Json.JsonElement layout)
            && layout.ValueKind == System.Text.Json.JsonValueKind.Object
            && layout.TryGetProperty(field, out System.Text.Json.JsonElement flagEl)
            && (flagEl.ValueKind == System.Text.Json.JsonValueKind.True || flagEl.ValueKind == System.Text.Json.JsonValueKind.False))
        {
            return flagEl.GetBoolean();
        }

        return fallback;
    }

    public static bool ResolveShowControls(Definition? skin) => ResolveLayoutBool(skin, "show_controls", fallback: true);

    public static bool ResolveShowHotbar(Definition? skin) => ResolveLayoutBool(skin, "show_hotbar", fallback: true);

    public static bool ResolveShowPortraits(Definition? skin) => ResolveLayoutBool(skin, "show_portraits", fallback: true);

    public static IReadOnlyList<SkinLayoutPart> Parts { get; } =
    [
        new("log_share", "Log share", 0.15, 0.7, 0.36, "How much of the main column the text log under the view takes"),
        new("dock_share", "HUD dock width", 0.2, 0.65, 0.38, "How much of the journal row width the beside-log HUD dock takes when active"),
        new("side_width", "Side column", 18, 50, 26, "Width of the status, portraits, map and context column, in percent of the window"),
        new("text_scale", "Text scale", 0.6, 2, 1, "How large text is, relative to the window"),
        new("log_text_scale", "Log text scale", 0.6, 1.5, 1, "How large journal/log prose is relative to panel text"),
        new("control_scale", "Controls scale", 0.6, 2.5, 1, "How large the movement pad and command buttons are"),
        new("portrait_scale", "Portrait size", 0.5, 2.5, 1, "How large portrait cards are"),
        new("map_scale", "Minimap scale", 0.7, 2.2, 1.0, "Scale multiplier for the widescreen minimap width and max-height"),
        new("ultrawide_from", "Ultrawide from", 1.5, 4, 2.1, "The window aspect ratio (width / height) from which portraits get their own column"),
        new("tall_below", "Tall below", 0.5, 1.5, 1.1, "The window aspect ratio below which the panels stack in one column"),
    ];

    /// <summary>The defaults with the given values laid over them.</summary>
    public static Dictionary<string, double> Over(IReadOnlyDictionary<string, double>? values)
    {
        Dictionary<string, double> layout = Parts.ToDictionary(part => part.Name, part => part.Default);
        foreach ((string name, double value) in values ?? new Dictionary<string, double>())
        {
            layout[name] = value;
        }

        return layout;
    }

    /// <summary>What is wrong with the given values, by part name: unknown parts, values out of range, and arrangements that overlap.</summary>
    public static List<(string Part, string Problem)> Problems(IReadOnlyDictionary<string, double> values)
    {
        List<(string, string)> problems = [];
        foreach ((string name, double value) in values)
        {
            if (Parts.FirstOrDefault(part => part.Name == name) is not SkinLayoutPart part)
            {
                problems.Add((name, $"'{name}' is not a layout part; parts are {string.Join(", ", Parts.Select(entry => entry.Name))}."));
            }
            else if (double.IsNaN(value) || value < part.Minimum || value > part.Maximum)
            {
                problems.Add((name, $"{name} is {value}; it must be from {part.Minimum} to {part.Maximum}."));
            }
        }

        Dictionary<string, double> layout = Over(values);
        if (layout["tall_below"] >= layout["ultrawide_from"])
        {
            string at = values.ContainsKey("tall_below") ? "tall_below" : "ultrawide_from";
            problems.Add((at, $"tall_below ({layout["tall_below"]}) must be under ultrawide_from ({layout["ultrawide_from"]}), or no window would use the standard arrangement."));
        }

        return problems;
    }
}
