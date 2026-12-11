using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>An evaluated campaign HUD readout projected to the UI.</summary>
public sealed record HudEntry(string Id, string Label, string Value, string Slot);

/// <summary>An available campaign exploration action projected to the UI and CLI.</summary>
public sealed record CampaignActionSummary(string Id, string Label);

/// <summary>A visible checklist objective inside a Codex / Quest Journal entry.</summary>
public sealed record CodexStep(string Text, bool Done);

/// <summary>An unlocked campaign Codex / Quest Journal entry projected to the UI and CLI.</summary>
public sealed record CodexEntry(
    string Id,
    string Category,
    string Title,
    string Text,
    string? Status = null,
    IReadOnlyList<CodexStep>? Steps = null);

/// <summary>Compact party-member snapshot for <see cref="JournalOverview"/>.</summary>
public sealed record JournalPartyMember(
    string Name,
    string ClassName,
    int Level,
    IReadOnlyList<string> Tracks,
    bool LevelReady,
    IReadOnlyList<string> Conditions);

/// <summary>Baseline "who am I and what am I doing" campaign overview for <c>journal</c> and <c>observe --section journal</c>.</summary>
public sealed record JournalOverview(
    string CampaignName,
    string AreaId,
    string AreaName,
    int X,
    int Y,
    string Facing,
    decimal ElapsedDays,
    long ElapsedSteps,
    bool Ended,
    IReadOnlyList<JournalPartyMember> Party,
    IReadOnlyList<string> Currencies,
    IReadOnlyList<HudEntry> Hud,
    IReadOnlyList<CodexEntry> ActiveQuests,
    IReadOnlyList<CodexEntry> CompletedQuests,
    IReadOnlyList<CodexEntry> Clues);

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

            List<CodexStep> steps = [];
            bool hasSteps = item.TryGetProperty("steps", out JsonElement stepsEl);
            if (hasSteps)
            {
                int stepIndex = 0;
                foreach (JsonElement step in stepsEl.EnumerateArray())
                {
                    string stepPath = $"{path}.steps[{stepIndex}]";
                    if (step.TryGetProperty("when", out _) && !IsTrue(_state.Campaign, $"{stepPath}.when"))
                    {
                        stepIndex++;
                        continue;
                    }

                    string stepText = step.GetProperty("text").GetString()!;
                    bool stepDone = step.TryGetProperty("done", out _) && IsTrue(_state.Campaign, $"{stepPath}.done");
                    steps.Add(new CodexStep(stepText, stepDone));
                    stepIndex++;
                }
            }

            string? status = null;
            if (item.TryGetProperty("done", out _))
            {
                status = IsTrue(_state.Campaign, $"{path}.done") ? "done" : "active";
            }
            else if (hasSteps)
            {
                status = steps.Count > 0 && steps.All(step => step.Done) ? "done" : "active";
            }

            entries.Add(new CodexEntry(id, category, title, text, status, steps.Count > 0 ? steps : null));
            index++;
        }

        return entries;
    }

    /// <summary>
    /// Builds a compact baseline overview of campaign identity, current position,
    /// party condition, active HUD readouts, active/completed quests, and clues.
    /// </summary>
    public JournalOverview EvaluateJournal()
    {
        Evaluator evaluator = new(_rules, null);
        List<JournalPartyMember> party = [];
        foreach (Character character in _state.Party)
        {
            Creature creature = character.ToCreature();
            List<string> tracks = _rules.Tracks.Values
                .Select(track => (Track: track, Max: evaluator.TrackMax(creature, track)))
                .Where(entry => entry.Max != 0)
                .Select(entry => $"{entry.Track.Name.ToLowerInvariant()} {Fact(creature.Track(entry.Track.Id).Current ?? 0)}/{Fact(entry.Max)}")
                .ToList();
            List<string> conditions = character.Conditions
                .Select(condition => condition.Name)
                .ToList();
            string className = string.IsNullOrWhiteSpace(character.ClassText)
                ? (character.Class?.Name ?? "Adventurer")
                : character.ClassText;
            party.Add(new JournalPartyMember(
                character.Name,
                className,
                character.Level,
                tracks,
                CharacterRules.ReadyToLevel(_rules, character),
                conditions));
        }

        List<string> currencies = [];
        foreach (Definition currency in _rules.Currencies.Values)
        {
            decimal total = _state.Party.Sum(character => character.Balances.GetValueOrDefault(currency.Id));
            currencies.Add($"{currency.Name} {Fact(total)}");
        }

        IReadOnlyList<HudEntry> hud = EvaluateHud();
        IReadOnlyList<CodexEntry> codex = EvaluateCodex();
        List<CodexEntry> activeQuests = codex.Where(entry => entry.Status == "active").ToList();
        List<CodexEntry> completedQuests = codex.Where(entry => entry.Status == "done").ToList();
        List<CodexEntry> clues = codex.Where(entry => entry.Status is null).ToList();

        return new JournalOverview(
            _state.Campaign.Name,
            _state.Area.QualifiedId,
            _state.Area.Name,
            _state.X,
            _state.Y,
            _state.Facing.ToString().ToLowerInvariant(),
            _state.ElapsedDays,
            _state.ElapsedSteps,
            _state.Ended,
            party,
            currencies,
            hud,
            activeQuests,
            completedQuests,
            clues);
    }

    /// <summary>Formats the live <see cref="JournalOverview"/> into concise player/agent lines.</summary>
    public IReadOnlyList<string> FormatJournalLines()
    {
        JournalOverview overview = EvaluateJournal();
        List<string> lines = [];

        string endedSuffix = overview.Ended ? " [ENDED]" : "";
        lines.Add($"{overview.CampaignName} — {overview.AreaName} [{overview.X}, {overview.Y}] facing {overview.Facing} (day {Fact(overview.ElapsedDays)}, {overview.ElapsedSteps} steps){endedSuffix}");

        if (overview.Party.Count == 0)
        {
            lines.Add("Party: none.");
        }
        else
        {
            foreach (JournalPartyMember member in overview.Party)
            {
                string tracks = member.Tracks.Count > 0 ? $", {string.Join(", ", member.Tracks)}" : "";
                string ready = member.LevelReady ? ", level ready" : "";
                string conds = member.Conditions.Count > 0 ? $", {string.Join(", ", member.Conditions)}" : "";
                lines.Add($"Party: {member.Name} ({member.ClassName}{tracks}{ready}{conds})");
            }
        }

        if (overview.Currencies.Count > 0)
        {
            lines.Add($"Wealth: {string.Join(" | ", overview.Currencies)}");
        }

        if (overview.Hud.Count > 0)
        {
            lines.Add($"Status: {string.Join(" | ", overview.Hud.Select(h => $"{h.Label}={h.Value}"))}");
        }

        if (overview.ActiveQuests.Count > 0)
        {
            lines.Add("Active Quests:");
            foreach (CodexEntry quest in overview.ActiveQuests)
            {
                lines.Add($"- [ACTIVE] {quest.Title}: {quest.Text}");
                if (quest.Steps is { Count: > 0 })
                {
                    foreach (CodexStep step in quest.Steps)
                    {
                        lines.Add($"  [{(step.Done ? "x" : " ")}] {step.Text}");
                    }
                }
            }
        }

        if (overview.CompletedQuests.Count > 0)
        {
            lines.Add("Completed Quests:");
            foreach (CodexEntry quest in overview.CompletedQuests)
            {
                lines.Add($"- [DONE] {quest.Title}: {quest.Text}");
            }
        }

        if (overview.Clues.Count > 0)
        {
            lines.Add($"Codex ({overview.Clues.Count}):");
            foreach (CodexEntry clue in overview.Clues)
            {
                lines.Add($"- [{clue.Category}] {clue.Title}: {clue.Text}");
            }
        }
        else if (overview.ActiveQuests.Count == 0 && overview.CompletedQuests.Count == 0)
        {
            lines.Add("Journal: no quest or codex entries discovered yet.");
        }

        return lines;
    }

    private void ShowJournal(List<PlayFact> facts)
    {
        foreach (string line in FormatJournalLines())
        {
            facts.Add(new TextFact(line));
        }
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
            string tag = entry.Status switch
            {
                "done" => $"{entry.Category} | DONE",
                "active" => $"{entry.Category} | ACTIVE",
                _ => entry.Category,
            };
            facts.Add(new TextFact($"[{tag}] {entry.Title}: {entry.Text}"));
            if (entry.Steps is { Count: > 0 })
            {
                foreach (CodexStep step in entry.Steps)
                {
                    facts.Add(new TextFact($"  [{(step.Done ? "x" : " ")}] {step.Text}"));
                }
            }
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
            Chain.Run(evt, dice, facts);
            PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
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

        AreaMap map = Grid.Map(targetArea);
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
        return Chain.Next(evt, "$.next");
    }

    private Value EvaluateDeterministic(Definition owner, string path, Definition? scopeArea = null)
    {
        Evaluator evaluator = new(_rules, null);
        Definition area = scopeArea ?? (owner.Type == DefinitionTypes.Area ? owner : _state.Area);
        return Located(owner, path, () => evaluator.Evaluate(_rules.Expression(owner, path), Operations.Scope(area: area)));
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
