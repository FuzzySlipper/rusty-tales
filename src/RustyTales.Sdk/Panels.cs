using System.Text.Json;
using System.Text.RegularExpressions;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Sdk;

/// <summary>
/// The module UI panel contract: a <c>panel</c> definition declares what a panel
/// shows from one part of the session projection and the text commands its
/// controls send. The Game's DOM draws every panel from its declaration, so a
/// data module, a script module and a baked native domain's module declare
/// panels the same way, and a panel can do nothing a text command can't: every
/// action is a command line, reachable from <c>tales play</c>, <c>tales live</c>
/// and the in-game console.
/// </summary>
public static partial class Panels
{
    /// <summary>The <c>source</c> that reads the declaring module's own script state.</summary>
    public const string ScriptsSource = "scripts";

    /// <summary>The <c>source</c> prefix (<c>"view:&lt;name&gt;"</c> or <c>"view:&lt;module&gt;:&lt;name&gt;"</c>) that reads a module script's pure <c>project()</c> view.</summary>
    public const string ViewSourcePrefix = "view:";

    public const string BindingHelp =
        "Text in braces is read from the projection: {field} or {field.sub} from the row or cell being drawn, else from the panel's source; {$.field} from the source itself; {$scripts.<module>.<field>} from any loaded module's script state; {name.field} from what a list or grid's pick, a choice or an input named name holds. A value missing or empty draws as nothing, and an action whose command needs one is unavailable.";

    private const string Braces = "Braces read the projection: {field} (`tales schema panel-controls`).";

    private const string WhenHelp = "A path into the projection (as in braces, without them, such as open or draft.moves); the control shows while it is present and not false, 0 or empty. A leading ! shows it while it isn't.";

    private static Field When { get; } = new("when", new TextKind(), false, WhenHelp);

    /// <summary>A button: its label, the command line it sends and when it can.</summary>
    public static ObjectKind Action { get; } = new(
    [
        new("label", new TextKind(), true, "What the button says. " + Braces),
        new("command", new TextKind(), true, "The command line it sends, starting with a command's verb (`help` lists them; a module's script commands too), such as \"withdraw {number}\". The same line typed in the console or `tales play` does the same."),
        new("enabled", new TextKind(), false, "A path that must hold for the button to be pressed (a disabled button still shows). " + WhenHelp),
        new("key", new TextKind(), false, "A key that presses it while the panel is open: a letter or digit, or a name such as F2, optionally Shift+ (may also use {field} bindings). Pick one the game doesn't take for play (W, A, S, D, the arrows, X, L, I, the digits, Enter, Space, Escape)."),
        new("icon", new TextKind(), false, "Optional icon for square hotbar/action tiles: either an asset ID in the picture slot (such as \"art:fire_bolt_icon\") or a projection binding in braces (such as \"{icon}\" reading a picture object or qualified asset ID)."),
        new("tip", new TextKind(), false, "Optional tooltip text shown on hover (overrides the default command preview). " + Braces),
        new("confirm", new TextKind(), false, "A question asked before it sends, such as \"Discard the draft?\"."),
        When,
    ]);

    private static Field Badges { get; } = new("badges", new ListKind(new ObjectKind(
    [
        new("text", new TextKind(), true, "The badge's text. " + Braces),
        new("tone", new EnumKind(["plain", "good", "bad"]), false, "plain (default), good or bad, such as bad for an exposed approach."),
        When,
    ])), false, "Short tags drawn after the label, each while its when holds.");

    private static Field Pick { get; } = new("pick", new TextKind(), false, "A name that makes its rows (cells) pickable: the picked one's fields read as {name.field} elsewhere in the panel, and arrow keys and Enter pick by keyboard.");

    private static Field RememberBy { get; } = new("remember_by", new TextKind(), false, "Optional projection path (such as \"selected_member\" or \"$.member_id\") so this pick, choice, or tab selection is remembered separately per key (for example per party member in a spellbook).");

    private static Field Draggable { get; } = new("draggable", new ObjectKind(
    [
        new("kind", new EnumKind(["item", "spell", "action", "skill", "panel_item"]), true, "Payload kind carried while dragging this row or item."),
        new("id", new TextKind(), true, "Payload ID template (read from the row, for example \"{id}\"). " + Braces),
        new("label", new TextKind(), false, "Optional ghost pill label template (defaults to the row label). " + Braces),
        new("member", new TextKind(), false, "Optional 1-based source member index template (for example \"{member}\"). " + Braces),
    ]), false, "Makes each rendered row/item draggable onto the world viewport, portraits, hotbar slots, and panel drop zones.");

    /// <summary>The kinds of control a panel's body holds, under <c>"kind"</c>.</summary>
    public static TaggedKind Control { get; } = new("kind", "a panel control", () => Controls!, "panel-controls", [When]);

    public static IReadOnlyList<DefinitionType> Controls { get; } =
    [
        new("text", "A line of text.", [
            new("text", new TextKind(), true, "The text. " + Braces),
            new("style", new EnumKind(["plain", "title", "note", "mono"]), false, "How it's set: plain (default), title, note (smaller, muted) or mono (fixed width, keeping line breaks, for a picture the game draws in characters)."),
        ], """{ "kind": "text", "text": "Stored: {stored_count} item(s)" }"""),
        new("meter", "A bar: a value against its maximum, or a fraction from 0 to 1.", [
            new("label", new TextKind(), false, "What it measures. " + Braces),
            new("value", new TextKind(), true, "The path of its value."),
            new("max", new TextKind(), false, "The path of its maximum; without one the value is a fraction from 0 to 1."),
            new("text", new TextKind(), false, "Text drawn over it (default value/max, or the percentage). " + Braces),
        ], """{ "kind": "meter", "label": "Charge", "value": "charge", "max": "charge_max" }"""),
        new("image", "A picture the projection carries (a portrait, an icon, an item's picture).", [
            new("picture", new TextKind(), true, "The path of the picture in the projection."),
            new("label", new TextKind(), false, "Its caption and accessible name. " + Braces),
        ], """{ "kind": "image", "picture": "portrait", "label": "{name}" }"""),
        new("list", "Rows or cards drawn from a list in the projection, each with optional nested controls, badges, picture, and buttons.", [
            new("items", new TextKind(), true, "The path of the list."),
            new("label", new TextKind(), false, "Each row's primary text, read from the row (required unless body is given). " + Braces),
            new("detail", new TextKind(), false, "A second, muted line for each row."),
            new("tip", new TextKind(), false, "Each row's tooltip."),
            new("picture", new TextKind(), false, "The path of each row's picture, in the row."),
            new("layout", new EnumKind(["list", "grid", "tiles"]), false, "How items lay out: \"list\" (default, stacked rows), or \"grid\" / \"tiles\" (multi-column cards/tiles, for pack item grids or 4-portrait HUD bars)."),
            new("columns", new TextKind(), false, "Optional positive column count for grid/tiles layout (a number or {path})."),
            Badges,
            Pick,
            RememberBy,
            Draggable,
            new("body", new ListKind(Control), false, "Optional nested controls rendered inside each row (meters, images, text, sections, actions), reading the row's fields."),
            new("actions", new ListKind(Action), false, "Buttons on each row, reading the row's fields."),
            new("empty", new TextKind(), false, "What shows when the list is empty."),
        ], """{ "kind": "list", "items": "stored", "label": "{name}", "badges": [ { "text": "cursed", "when": "cursed" } ], "actions": [ { "label": "Withdraw", "command": "withdraw {number}" } ], "empty": "The vault is empty." }"""),
        new("grid", "A board of rows and columns whose cells come from a list in the projection, each at the row and column its own fields give; a place with no entry is empty. With pick, a cell is picked, then placed on another, which sends place; without it, the board only shows.", [
            new("rows", new TextKind(), false, "How many rows, from row 0: a number, or a path such as {ranks}. Without rows and cols the board spans the rows and columns its cells stand in, negative ones too, so a board of positions around 0, 0 draws as it stands."),
            new("cols", new TextKind(), false, "How many columns, from column 0: a number, or a path such as {files}."),
            new("cells", new TextKind(), true, "The path of the list of cells."),
            new("row", new TextKind(), true, "The path in a cell of its row, a whole number (drawn top to bottom), such as rank, or at.1 for the second number of a cell's at."),
            new("col", new TextKind(), true, "The path in a cell of its column, a whole number (drawn left to right), such as file or at.0."),
            new("label", new TextKind(), true, "A cell's text, read from the cell. Every cell, empty or not, also reads {row} and {col} as its place on the board."),
            new("empty", new TextKind(), false, "The text of a place with no cell (default ·), reading {row} and {col}."),
            new("detail", new TextKind(), false, "A second, muted line for a cell."),
            new("tip", new TextKind(), false, "A cell's tooltip."),
            new("picture", new TextKind(), false, "Optional path inside each cell to a picture object (for example \"portrait\") rendered as a miniature thumbnail inside occupied cells."),
            new("meter", new TextOrObjectKind(
            [
                new("value", new TextKind(), true, "Path inside each cell to the meter's current value (for example \"hp\")."),
                new("max", new TextKind(), false, "Optional path inside each cell to the meter's maximum (for example \"hp_max\"). Without max, value is treated as a 0..1 fraction."),
            ]), false, "Optional slim vital progress bar pinned to the bottom edge of each occupied cell (either a 0..1 fraction path such as \"hp_fraction\", or { \"value\": \"hp\", \"max\": \"hp_max\" })."),
            new("tone", new TextKind(), false, "Optional template or path evaluated per cell (for example \"{portrait_state}\" or \"{action.phase}\"), emitted as data-tone / data-phase attributes so built-in CSS micro-FX apply cleanly."),
            new("backdrop", new TextKind(), false, "Optional picture asset ID rendered behind the grid (background: url(...) center / contain no-repeat), for ornamental bezels such as a circular directional formation ring."),
            new("compact", new BooleanKind(), false, "If true, renders tight medallion cells (~48-52px square) suited for dock: \"center_hud\" without inflating HUD height (default false)."),
            Badges,
            new("pick", new TextKind(), false, "The name a picked cell's fields read as ({name.field}), as for a list; arrow keys move over the board and Enter picks and places. Only a cell whose label reads something can be picked."),
            RememberBy,
            new("place", Action, false, "The button that places the picked cell on another: its command reads the picked cell as {from.field} and the other as {to.field}, empty or not, such as \"formation place {from.member} {to.at.0},{to.at.1}\", and so do its when, enabled, label and confirm. Pressing Enter (or clicking) on a second cell sends it, while its when and enabled hold; with confirm, the first press asks and the second sends."),
            new("rows_label", new TextKind(), false, "Text drawn at the left of each row, reading {row}, such as \"Rank {row}\"."),
            new("cols_label", new TextKind(), false, "Text drawn above each column, reading {col}."),
        ], """{ "kind": "grid", "cells": "positions", "row": "at.1", "col": "at.0", "label": "{member}", "detail": "{label}", "pick": "slot", "place": { "label": "Move here", "command": "formation place {from.member} {to.at.0},{to.at.1}", "enabled": "to.at" } }"""),
        new("actions", "A row of buttons.", [
            new("actions", new ListKind(Action), true, "The buttons."),
        ], """{ "kind": "actions", "actions": [ { "label": "Leave vault", "command": "leave", "key": "Escape" } ] }"""),
        new("choice", "A drop-down the player picks from, held by the panel until it sends: its pick reads as {name.field}.", [
            new("name", new TextKind(), true, "The name the picked option's fields read as."),
            new("label", new TextKind(), false, "What it asks for."),
            new("options", new TextKind(), true, "The path of the list of options."),
            new("text", new TextKind(), true, "What each option says, read from the option."),
            RememberBy,
        ], """{ "kind": "choice", "name": "target", "label": "Target", "options": "targets", "text": "{name}" }"""),
        new("input", "A box the player types a word, line or number into, held by the panel until it sends: it reads as {name}.", [
            new("name", new TextKind(), true, "The name the typed value reads as."),
            new("label", new TextKind(), false, "What it asks for."),
            new("input", new EnumKind(["text", "number", "line"]), false, "text (default, one word), line (multi-word text, auto-quoted in command lines), or number."),
            new("start", new TextKind(), false, "What it holds when the panel opens. " + Braces),
        ], """{ "kind": "input", "name": "amount", "label": "Amount", "input": "number", "start": "10" }"""),
        new("drop_zone", "A declarative drag-and-drop target zone accepting items, spells, actions, skills, or panel items and dispatching a command template or `ui-drop`.", [
            new("id", new TextKind(), true, "Zone identifier passed as target_id to `ui-drop`."),
            new("label", new TextKind(), true, "Zone caption shown inside the drop target. " + Braces),
            new("accepts", new ListKind(new EnumKind(["item", "spell", "action", "skill", "panel_item"])), false, "Optional list of accepted drag payload kinds (accepts all kinds when omitted)."),
            new("command", new TextKind(), false, "Optional command template run on drop (supports {id}, {kind}, {member}, plus panel bindings). Without it, dispatches `ui-drop <kind> <id> panel <zone_id> [member]`."),
        ], """{ "kind": "drop_zone", "id": "cauldron", "label": "Drop reagent here", "accepts": ["item"], "command": "brew {id}" }"""),
        new("section", "Controls grouped under a heading.", [
            new("title", new TextKind(), false, "The heading. " + Braces),
            new("layout", new EnumKind(["column", "row"]), false, "column (default) stacks the controls; row sets them side by side."),
            new("body", new ListKind(Control), true, "Its controls."),
        ], """{ "kind": "section", "title": "Coins", "body": [ { "kind": "text", "text": "{coins}" } ] }"""),
        new("tabs", "Pages the player switches between with the tab buttons or Shift+Left and Shift+Right; supports either static tabs or dynamic list-driven tabs (items + title + body). Which page shows is the panel's own and sends nothing.", [
            new("tabs", new ListKind(new ObjectKind(
            [
                new("title", new TextKind(), true, "The tab's title. " + Braces),
                When,
                new("body", new ListKind(Control), true, "The page's controls."),
            ])), false, "Static pages (required unless items is given)."),
            new("items", new TextKind(), false, "Optional path to a list in the projection whose entries generate tabs dynamically (e.g. magic schools or journal books)."),
            new("title", new TextKind(), false, "Tab title template for dynamic items, reading each item's fields (e.g. \"{name}\")."),
            new("id", new TextKind(), false, "Optional stable key path inside each dynamic tab item so the selected tab stays matched across updates."),
            new("body", new ListKind(Control), false, "Controls rendered inside the active dynamic tab page, reading the active item's fields."),
            Pick,
            RememberBy,
        ], """{ "kind": "tabs", "items": "schools", "id": "id", "title": "{name}", "remember_by": "selected_member", "body": [ { "kind": "list", "items": "spells", "label": "{name}" } ] }"""),
        new("svg", "An inline SVG canvas drawn from published coordinate shapes in the projection (for minimaps, automaps, compasses, or gauges).", [
            new("view_box", new TextKind(), true, "The SVG viewBox, e.g. \"0 0 120 120\" or \"{view_box}\". " + Braces),
            new("shapes", new TextKind(), true, "Path to the list of shapes in the projection. Each shape has kind (rect, circle, line, polygon, polyline, path, text), geometry fields (x, y, width, height, cx, cy, r, x1, y1, x2, y2, points, d, text), and optional presentation attributes (fill, stroke, stroke_width, opacity, font_size, text_anchor, class)."),
            new("width", new TextKind(), false, "Optional CSS width (e.g. \"160px\" or \"100%\")."),
            new("height", new TextKind(), false, "Optional CSS height (e.g. \"160px\")."),
            new("label", new TextKind(), false, "Accessible label and optional caption. " + Braces),
        ], """{ "kind": "svg", "view_box": "0 0 100 100", "shapes": "minimap_shapes", "width": "140px", "height": "140px", "label": "Minimap" }"""),
    ];

    public static DefinitionType Type { get; } = new(
        "panel",
        "A panel the Game draws over the view from one part of the session projection: text, bars, pictures, lists, a board of cells, buttons, choices and inputs, each button a command line. Panels hold no game state: what they show is the projection, and what they do is a command, so the console and `tales play` reach everything a panel does. A panel shows while its source has a value and its when holds; with a key, the player also opens and closes it. Run `tales schema panel-controls` for the controls.",
        [
            new("title", new TextKind(), true, "The panel's title. " + Braces),
            new("source", new TextKind(), true, $"The projection key it reads: a domain's slice (`tales schema domains` lists them), \"{ScriptsSource}\" for the declaring module's script state, or \"{ViewSourcePrefix}<name>\" (or \"{ViewSourcePrefix}<module>:<name>\") for a module script's pure project() view."),
            When,
            new("key", new TextKind(), false, "A key that opens and closes it (a letter, or a name such as F3, optionally Shift+). Without one it shows whenever its source and when hold, as a shop does."),
            new("placement", new EnumKind(["overlay", "hud", "fullscreen"]), false, "Where the panel draws: \"overlay\" (default, a dialog over the view), \"hud\" (non-blocking, docked beside play without pausing), or \"fullscreen\" (full-viewport screen covering all HUD chrome, ideal for module-owned character creation, title/briefing flows, or endings)."),
            new("pause", new BooleanKind(), false, "Whether an \"overlay\" or \"fullscreen\" panel pauses real-time play while open (default true). Set to false so real-time games keep running behind open screens. Ignored for \"hud\" panels, which never pause."),
            new("dock", new EnumKind(["controls", "beside_log", "bottom_hotbar", "center_hud"]), false, "Where a \"hud\" panel docks: \"controls\" (default, inside the bottom-right controls box), \"beside_log\" (a dedicated panel beside a narrowed journal under the view), \"bottom_hotbar\" (a compact horizontal hotbar strip under the center HUD in \"widescreen_bar\" layout), or \"center_hud\" (the primary bottom-center HUD cluster in \"widescreen_bar\", framed by hud_chrome and hud_center_cap above hud_divider and bottom_hotbar; falls back to controls in classic layout). Ignored for \"overlay\" panels."),
            new("body", new ListKind(Control), true, "Its controls, top to bottom."),
        ],
        """{ "type": "panel", "id": "vault_panel", "title": "Vault", "source": "vault", "body": [ { "kind": "text", "text": "{text}" }, { "kind": "list", "items": "stored", "label": "{name}", "actions": [ { "label": "Withdraw", "command": "withdraw {number}" } ], "empty": "The vault is empty." }, { "kind": "actions", "actions": [ { "label": "Leave", "command": "leave", "key": "Escape" } ] } ] }""");

    /// <summary>Every command line a panel's controls send, with its JSON path.</summary>
    public static IEnumerable<(string Path, string Command)> Commands(JsonElement panel)
    {
        return Walk(panel, "$", "command");
    }

    /// <summary>Every action icon declared on a panel's controls, with its JSON path.</summary>
    public static IEnumerable<(string Path, string Icon)> ActionIcons(JsonElement panel)
    {
        return Walk(panel, "$", "icon");
    }

    /// <summary>The verb a command line starts with, or null when it starts with a binding.</summary>
    public static string? VerbOf(string command)
    {
        string first = command.TrimStart().Split(' ', 2)[0];
        return first.Length == 0 || first.Contains('{') ? null : first.ToLowerInvariant();
    }

    /// <summary>The names a panel's picks, choices and inputs hold values under.</summary>
    public static IEnumerable<string> HeldNames(JsonElement panel)
    {
        foreach (JsonElement control in AllControls(panel))
        {
            foreach (string field in (string[])["pick", "name"])
            {
                if (control.TryGetProperty(field, out JsonElement name) && name.ValueKind == JsonValueKind.String)
                {
                    yield return name.GetString()!;
                }
            }
        }
    }

    [GeneratedRegex(@"\{([^{}]*)\}")]
    public static partial Regex Binding();

    private static IEnumerable<JsonElement> AllControls(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("kind", out _))
            {
                yield return node;
            }

            foreach (JsonProperty property in node.EnumerateObject())
            {
                foreach (JsonElement inner in AllControls(property.Value))
                {
                    yield return inner;
                }
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in node.EnumerateArray())
            {
                foreach (JsonElement inner in AllControls(item))
                {
                    yield return inner;
                }
            }
        }
    }

    private static IEnumerable<(string Path, string Value)> Walk(JsonElement node, string path, string fieldName)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in node.EnumerateObject())
            {
                string at = $"{path}.{property.Name}";
                if (property.Name == fieldName && property.Value.ValueKind == JsonValueKind.String)
                {
                    yield return (at, property.Value.GetString()!);
                }
                else
                {
                    foreach ((string, string) inner in Walk(property.Value, at, fieldName))
                    {
                        yield return inner;
                    }
                }
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in node.EnumerateArray())
            {
                foreach ((string, string) inner in Walk(item, $"{path}[{index}]", fieldName))
                {
                    yield return inner;
                }

                index++;
            }
        }
    }
}
