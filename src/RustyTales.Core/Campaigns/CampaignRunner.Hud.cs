using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Expressions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Campaigns;

/// <summary>An evaluated campaign HUD readout projected to the UI.</summary>
public sealed record HudEntry(string Id, string Label, string Value, string Slot);

/// <summary>An available campaign exploration action projected to the UI and CLI.</summary>
public sealed record CampaignActionSummary(string Id, string Label);

/// <summary>An unlocked campaign Codex / Quest Notes entry projected to the UI and CLI.</summary>
public sealed record CodexEntry(string Id, string Category, string Title, string Text);

public sealed partial class CampaignRunner
{
    /// <summary>
    /// Evaluates the campaign's declarative <c>hud</c> entries against current campaign and area state,
    /// returning only entries whose optional <c>when</c> guard holds.
    /// </summary>
    public IReadOnlyList<HudEntry> EvaluateHud()
    {
        if (!_state.Campaign.Json.TryGetProperty("hud", out JsonElement hud))
        {
            return [];
        }

        List<HudEntry> entries = [];
        int index = 0;
        foreach (JsonElement item in hud.EnumerateArray())
        {
            string path = $"$.hud[{index}]";
            if (item.TryGetProperty("when", out _) && !IsTrue(_state.Campaign, $"{path}.when"))
            {
                index++;
                continue;
            }

            string id = item.TryGetProperty("id", out JsonElement idEl)
                ? idEl.GetString()!
                : $"hud_{index + 1}";
            string label = item.GetProperty("label").GetString()!;
            string slot = item.TryGetProperty("slot", out JsonElement slotEl)
                ? slotEl.GetString()!
                : "context";
            Value evaluated = EvaluateDeterministic(_state.Campaign, $"{path}.value");
            string text = FormatHudValue(evaluated);
            entries.Add(new HudEntry(id, label, text, slot));
            index++;
        }

        return entries;
    }

    /// <summary>
    /// Returns the campaign's declarative <c>actions</c> whose optional <c>when</c> guard currently holds.
    /// Empty while an interactive modal/event is awaiting input.
    /// </summary>
    public IReadOnlyList<CampaignActionSummary> AvailableCampaignActions()
    {
        if (IsAwaitingInput() || !_state.Campaign.Json.TryGetProperty("actions", out JsonElement actions))
        {
            return [];
        }

        List<CampaignActionSummary> available = [];
        int index = 0;
        foreach (JsonElement item in actions.EnumerateArray())
        {
            string path = $"$.actions[{index}]";
            if (!item.TryGetProperty("when", out _) || IsTrue(_state.Campaign, $"{path}.when"))
            {
                available.Add(new CampaignActionSummary(
                    item.GetProperty("id").GetString()!,
                    item.GetProperty("label").GetString()!));
            }

            index++;
        }

        return available;
    }

    /// <summary>
    /// Evaluates the campaign's declarative <c>codex</c> entries against current campaign and area state,
    /// returning unlocked entries whose optional <c>when</c> guard holds in authored order.
    /// </summary>
    public IReadOnlyList<CodexEntry> EvaluateCodex()
    {
        if (!_state.Campaign.Json.TryGetProperty("codex", out JsonElement codex))
        {
            return [];
        }

        List<CodexEntry> entries = [];
        int index = 0;
        foreach (JsonElement item in codex.EnumerateArray())
        {
            string path = $"$.codex[{index}]";
            if (item.TryGetProperty("when", out _) && !IsTrue(_state.Campaign, $"{path}.when"))
            {
                index++;
                continue;
            }

            string id = item.TryGetProperty("id", out JsonElement idEl)
                ? idEl.GetString()!
                : $"codex_{index + 1}";
            string category = item.GetProperty("category").GetString()!;
            string title = item.GetProperty("title").GetString()!;
            string text = item.GetProperty("text").GetString()!;
            entries.Add(new CodexEntry(id, category, title, text));
            index++;
        }

        return entries;
    }

    private void ShowCodex(string? categoryFilter, List<PlayFact> facts)
    {
        IReadOnlyList<CodexEntry> all = EvaluateCodex();
        if (all.Count == 0)
        {
            facts.Add(new TextFact("Your codex has no discovered entries yet."));
            return;
        }

        IReadOnlyList<CodexEntry> selected = all;
        if (!string.IsNullOrWhiteSpace(categoryFilter))
        {
            string query = categoryFilter.Trim();
            List<CodexEntry> exact = all
                .Where(entry => string.Equals(entry.Category, query, StringComparison.OrdinalIgnoreCase))
                .ToList();
            selected = exact.Count > 0
                ? exact
                : all.Where(entry => entry.Category.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

            if (selected.Count == 0)
            {
                List<string> categories = all.Select(entry => entry.Category).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                facts.Add(new TextFact($"No codex entries match '{query}'. Categories: {string.Join(", ", categories)}."));
                return;
            }
        }

        foreach (CodexEntry entry in selected)
        {
            facts.Add(new TextFact($"[{entry.Category}] {entry.Title}: {entry.Text}"));
        }
    }

    private void Act(string actionId, DiceRoller dice, List<PlayFact> facts)
    {
        if (!TryRunCampaignAction(actionId, dice, facts))
        {
            IReadOnlyList<CampaignActionSummary> offered = AvailableCampaignActions();
            string suffix = offered.Count > 0
                ? $" Available actions: {string.Join(", ", offered.Select(a => a.Id))}."
                : " This campaign has no action with that id.";
            facts.Add(new RefusedFact($"There is no campaign action '{actionId}'.{suffix}"));
        }
    }

    private bool TryRunCampaignAction(string actionId, DiceRoller dice, List<PlayFact> facts)
    {
        if (!_state.Campaign.Json.TryGetProperty("actions", out JsonElement actions))
        {
            return false;
        }

        int index = 0;
        foreach (JsonElement item in actions.EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!;
            if (!string.Equals(id, actionId, StringComparison.OrdinalIgnoreCase))
            {
                index++;
                continue;
            }

            string path = $"$.actions[{index}]";
            string label = item.GetProperty("label").GetString()!;
            if (IsAwaitingInput())
            {
                facts.Add(new RefusedFact($"Finish the current interaction before taking '{label}'."));
                return true;
            }

            if (item.TryGetProperty("when", out _) && !IsTrue(_state.Campaign, $"{path}.when"))
            {
                facts.Add(new RefusedFact($"'{label}' is not available right now."));
                return true;
            }

            Definition evt = _rules.Reference(_state.Campaign, $"{path}.event");
            RunChain(evt, dice, facts);
            EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
            return true;
        }

        return false;
    }

    private Definition? MoveActorByEvent(Definition evt)
    {
        JsonElement json = evt.Json;
        Definition targetArea = json.TryGetProperty("area", out _)
            ? _rules.Reference(evt, "$.area")
            : _state.Area;
        string actorId = json.GetProperty("actor").GetString()!;

        bool declared = targetArea.Json.TryGetProperty("actors", out JsonElement actorsEl)
            && actorsEl.EnumerateArray().Any(a => string.Equals(a.GetProperty("id").GetString(), actorId, StringComparison.Ordinal));
        if (!declared)
        {
            throw new RuleFailure(new ModuleDiagnostic(
                "event.move-actor",
                $"Actor '{actorId}' is not declared in area '{targetArea.QualifiedId}'.",
                evt.Module,
                evt.File,
                "$.actor"));
        }

        int x;
        int y;
        if (json.TryGetProperty("at", out JsonElement atEl))
        {
            x = atEl[0].GetInt32();
            y = atEl[1].GetInt32();
        }
        else if (targetArea == _state.Area)
        {
            x = _state.X;
            y = _state.Y;
        }
        else
        {
            throw new RuleFailure(new ModuleDiagnostic(
                "event.move-actor",
                $"A move_actor event targeting another area ('{targetArea.QualifiedId}') must specify \"at\" coordinates when the party is in '{_state.Area.QualifiedId}'.",
                evt.Module,
                evt.File,
                "$.at"));
        }

        AreaMap map = Map(targetArea);
        if (!map.Contains(x, y))
        {
            throw new RuleFailure(new ModuleDiagnostic(
                "event.move-actor",
                $"Destination [{x}, {y}] is outside area '{targetArea.QualifiedId}' ({map.Width}×{map.Height}).",
                evt.Module,
                evt.File,
                "$.at"));
        }

        _state.SetActorPosition(targetArea, actorId, x, y);
        return Next(evt, "$.next");
    }

    private Value EvaluateDeterministic(Definition owner, string path, Definition? scopeArea = null)
    {
        Evaluator evaluator = new(_rules, null);
        Definition area = scopeArea ?? (owner.Type == DefinitionTypes.Area ? owner : _state.Area);
        return Located(owner, path, () => evaluator.Evaluate(_rules.Expression(owner, path), SceneScope(area: area)));
    }

    private static string FormatHudValue(Value value)
    {
        return value.Type switch
        {
            ExprType.Text => value.Text,
            ExprType.Boolean => value.Boolean ? "true" : "false",
            ExprType.Number => value.Number == decimal.Truncate(value.Number)
                ? decimal.Truncate(value.Number).ToString(CultureInfo.InvariantCulture)
                : value.Number.ToString("0.##", CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };
    }
}
