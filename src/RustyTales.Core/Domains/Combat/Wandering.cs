using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Wandering encounters (<see cref="CombatDomain"/>): the area's policy rolled after a step, over a running campaign.</summary>
public sealed class Wandering(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Checks the current area's (or cell zone's) step-based wandering encounter policy.</summary>
    internal void RollWandering(DiceRoller dice, List<PlayFact> facts)
    {
        Definition area = State.Area;
        if (!area.Json.TryGetProperty("wandering", out JsonElement basePolicy))
        {
            return;
        }

        string? zone = runner.Grid.CellOf(area, State.X, State.Y) is (JsonElement cell, _)
            && cell.TryGetProperty("zone", out JsonElement zoneEl)
            && zoneEl.ValueKind == JsonValueKind.String
            ? zoneEl.GetString()
            : ContinuousWorldDomain.Find(State.Domains) is { Active: true } pose && pose.Area == area
                ? pose.SurfaceId
                : null;
        JsonElement? zonePolicy = zone is not null
            && basePolicy.TryGetProperty("zones", out JsonElement zonesEl)
            && zonesEl.TryGetProperty(zone, out JsonElement matchedZone)
            ? matchedZone
            : null;
        string zonePath = zone is not null ? $"$.wandering.zones.{zone}" : "$.wandering";

        bool TryPolicyField(string name, out JsonElement value, out string path)
        {
            if (zonePolicy is JsonElement zp && zp.TryGetProperty(name, out value))
            {
                path = $"{zonePath}.{name}";
                return true;
            }

            if (basePolicy.TryGetProperty(name, out value))
            {
                path = $"$.wandering.{name}";
                return true;
            }

            value = default;
            path = "";
            return false;
        }

        int every = TryPolicyField("every", out JsonElement everyEl, out _) ? everyEl.GetInt32() : 1;
        if (every > 1 && State.ElapsedSteps % every != 0)
        {
            return;
        }

        if (TryPolicyField("when", out _, out string whenPath) && !runner.Evaluate(area, whenPath, dice).Boolean)
        {
            return;
        }

        bool scripted = TryPolicyField("scripted", out JsonElement scriptedEl, out _) && scriptedEl.ValueKind == JsonValueKind.True;
        bool hasChance = TryPolicyField("chance", out JsonElement chanceEl, out _);
        decimal chance = hasChance ? chanceEl.GetDecimal() : 0m;
        if (!scripted && (chance <= 0m || !dice.Chance(chance)))
        {
            return;
        }

        Definition? policyCombat = TryPolicyField("combat", out _, out string policyCombatPath)
            ? Rules.Reference(area, policyCombatPath)
            : null;

        // Ask wandering.select_encounter hook before static event/encounters table so scripts can
        // implement region/difficulty tables and dynamic multi-group + companion composition.
        CalendarDate calNow = runner.CurrentDate;
        int partyCount = State.Party.Count;
        decimal avgLevel = partyCount > 0 ? State.Party.Average(m => (decimal)m.Level) : 0m;
        int maxLevel = partyCount > 0 ? State.Party.Max(m => m.Level) : 0;
        bool selectionClaimed = Rules.Domains.TryAsk(
            RpgHooks.WanderingSelectEncounter,
            new CampaignContext(runner, dice, facts),
            new WanderingSelectQuery(
                area.QualifiedId,
                zone ?? string.Empty,
                State.X,
                State.Y,
                State.ElapsedSteps,
                State.ElapsedTurns,
                calNow.Hour,
                calNow.IsDaylight,
                State.ElapsedDays,
                partyCount,
                avgLevel,
                maxLevel),
            out WanderingSelectAnswer? selection);
        if (selectionClaimed && selection is null)
        {
            // The hook failed after it took the choice: no encounter this time.
            return;
        }

        if (selection?.Selection is JsonElement selected)
        {
            if (TryStartDynamicEncounter(selected, policyCombat, dice, facts))
            {
                return;
            }
        }

        // When the hook passes (null/undefined), delegate to the authored fallback table/event if declared (R12005-6).
        if (scripted && hasChance && (chance <= 0m || !dice.Chance(chance)))
        {
            return;
        }

        if (TryPolicyField("event", out _, out string eventPath))
        {
            runner.Chain.Run(Rules.Reference(area, eventPath), dice, facts);
            return;
        }

        if (!TryPolicyField("encounters", out JsonElement encountersEl, out string encountersPath))
        {
            return;
        }

        List<(Definition Encounter, int Weight)> pool = [];
        int totalWeight = 0;
        for (int index = 0; index < encountersEl.GetArrayLength(); index++)
        {
            JsonElement entry = encountersEl[index];
            string entryPath = $"{encountersPath}[{index}]";
            if (entry.TryGetProperty("when", out _) && !runner.Evaluate(area, $"{entryPath}.when", dice).Boolean)
            {
                continue;
            }

            Definition encounter = Rules.Reference(area, $"{entryPath}.encounter");
            int weight = entry.TryGetProperty("weight", out JsonElement weightEl) ? weightEl.GetInt32() : 1;
            pool.Add((encounter, weight));
            totalWeight += weight;
        }

        if (totalWeight <= 0)
        {
            return;
        }

        long pick = dice.Roll(1, totalWeight);
        Definition chosen = pool[^1].Encounter;
        long cursor = 0;
        foreach ((Definition encounter, int weight) in pool)
        {
            cursor += weight;
            if (pick <= cursor)
            {
                chosen = encounter;
                break;
            }
        }

        Definition combat = policyCombat ?? Rules.OfType(DefinitionTypes.Combat).Single();
        if (runner.Fights.StartFight(null, chosen, combat, dice, facts) is Definition next)
        {
            runner.Chain.Run(next, dice, facts);
        }
    }

    /// <summary>
    /// Interprets a script-supplied encounter selection: <c>"none"</c>, a qualified encounter/event ID,
    /// or a typed object <c>{ name?, combat?, event?, encounter?, groups?: [{ character, count, row?, group?, level?, identified? }] }</c>.
    /// </summary>
    internal bool TryStartDynamicEncounter(JsonElement root, Definition? defaultCombat, DiceRoller dice, List<PlayFact> facts)
    {
        if (root.ValueKind == JsonValueKind.String)
        {
            string trimmed = (root.GetString() ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                return false;
            }

            if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (Rules.Find(DefinitionTypes.Encounter, trimmed, out _) is Definition directEncounter)
            {
                Definition combatDef = defaultCombat ?? Rules.OfType(DefinitionTypes.Combat).First();
                if (runner.Fights.StartFight(null, directEncounter, combatDef, dice, facts) is Definition next)
                {
                    runner.Chain.Run(next, dice, facts);
                }

                return true;
            }

            if (Rules.Find(DefinitionTypes.Event, trimmed, out _) is Definition directEvent)
            {
                runner.Chain.Run(directEvent, dice, facts);
                return true;
            }

            return false;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (root.TryGetProperty("event", out JsonElement evtEl) && evtEl.ValueKind == JsonValueKind.String
            && Rules.Find(DefinitionTypes.Event, evtEl.GetString()!, out _) is Definition chainEvt)
        {
            runner.Chain.Run(chainEvt, dice, facts);
            return true;
        }

        Definition resolvedCombat = root.TryGetProperty("combat", out JsonElement combatEl) && combatEl.ValueKind == JsonValueKind.String
            ? Rules.Find(DefinitionTypes.Combat, combatEl.GetString()!, out _) ?? defaultCombat ?? Rules.OfType(DefinitionTypes.Combat).First()
            : defaultCombat ?? Rules.OfType(DefinitionTypes.Combat).First();

        if (!TryParseDynamicCombatOptions(Rules, root, "wandering.select_encounter", out DynamicCombatOptions? options, out string? optionsError))
        {
            facts.Add(new RefusedFact(optionsError!));
            return true;
        }

        if (root.TryGetProperty("encounter", out JsonElement encEl) && encEl.ValueKind == JsonValueKind.String
            && Rules.Find(DefinitionTypes.Encounter, encEl.GetString()!, out _) is Definition namedEnc)
        {
            if (runner.Fights.StartFight(null, namedEnc, resolvedCombat, dice, facts, options: options) is Definition next)
            {
                runner.Chain.Run(next, dice, facts);
            }

            return true;
        }

        JsonElement groupsEl = root.TryGetProperty("groups", out JsonElement gEl) && gEl.ValueKind == JsonValueKind.Array
            ? gEl
            : default;
        if (groupsEl.ValueKind != JsonValueKind.Array || groupsEl.GetArrayLength() == 0)
        {
            return false;
        }

        string encName = root.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nameEl.GetString())
            ? nameEl.GetString()!
            : "Encounter";
        Definition? compiled = CompileDynamicEncounter(encName, groupsEl, out string? error);
        if (compiled is null)
        {
            facts.Add(new RefusedFact($"Could not compose dynamic encounter: {error}"));
            return true;
        }

        if (runner.Fights.StartFight(null, compiled, resolvedCombat, dice, facts, options: options) is Definition afterFight)
        {
            runner.Chain.Run(afterFight, dice, facts);
        }

        return true;
    }

    internal static bool TryParseDynamicCombatOptions(
        RuleSet rules,
        JsonElement json,
        string caller,
        out DynamicCombatOptions? options,
        out string? error)
    {
        options = null;
        error = null;

        string? surprise = null;
        if (json.TryGetProperty("surprise", out JsonElement surpriseEl) && surpriseEl.ValueKind != JsonValueKind.Null)
        {
            if (surpriseEl.ValueKind != JsonValueKind.String || surpriseEl.GetString() is not ("party" or "enemies"))
            {
                error = $"{caller}: surprise must be \"party\" or \"enemies\".";
                return false;
            }

            surprise = surpriseEl.GetString();
        }

        int? surpriseRounds = null;
        if (json.TryGetProperty("surprise_rounds", out JsonElement roundsEl) && roundsEl.ValueKind != JsonValueKind.Null)
        {
            if (roundsEl.ValueKind != JsonValueKind.Number || !roundsEl.TryGetInt32(out int count) || count < 1)
            {
                error = $"{caller}: surprise_rounds must be a whole number >= 1.";
                return false;
            }

            if (surprise is null)
            {
                error = $"{caller}: surprise_rounds needs surprise to name \"party\" or \"enemies\".";
                return false;
            }

            surpriseRounds = count;
        }

        bool deferLoot = false;
        if (json.TryGetProperty("defer_loot", out JsonElement deferEl) && deferEl.ValueKind != JsonValueKind.Null)
        {
            if (deferEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = $"{caller}: defer_loot must be true or false.";
                return false;
            }

            deferLoot = deferEl.GetBoolean();
        }

        string? ResolveOptionalEvent(string field, out string? problem)
        {
            problem = null;
            if (!json.TryGetProperty(field, out JsonElement evEl) || evEl.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (evEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(evEl.GetString()))
            {
                problem = $"{caller}: {field} must be an event ID.";
                return null;
            }

            string id = evEl.GetString()!;
            Definition? found = rules.Find(DefinitionTypes.Event, id, out string? unknown);
            if (found is null)
            {
                problem = $"{caller}: {field} names unknown event \"{id}\" ({unknown}).";
                return null;
            }

            return found.QualifiedId;
        }

        string? onWin = ResolveOptionalEvent("on_win", out string? winErr);
        if (winErr is not null)
        {
            error = winErr;
            return false;
        }

        string? onLose = ResolveOptionalEvent("on_lose", out string? loseErr);
        if (loseErr is not null)
        {
            error = loseErr;
            return false;
        }

        string? onFlee = ResolveOptionalEvent("on_flee", out string? fleeErr);
        if (fleeErr is not null)
        {
            error = fleeErr;
            return false;
        }

        string? onDraw = ResolveOptionalEvent("on_draw", out string? drawErr);
        if (drawErr is not null)
        {
            error = drawErr;
            return false;
        }

        string? tag = null;
        if (json.TryGetProperty("tag", out JsonElement tagEl) && tagEl.ValueKind != JsonValueKind.Null)
        {
            if (tagEl.ValueKind != JsonValueKind.String)
            {
                error = $"{caller}: tag must be text.";
                return false;
            }

            string text = tagEl.GetString()!;
            if (!string.IsNullOrWhiteSpace(text))
            {
                tag = text;
            }
        }

        DynamicCombatOptions parsed = new(surprise, surpriseRounds, deferLoot, onWin, onLose, onFlee, onDraw, tag);
        options = parsed.IsEmpty ? null : parsed;
        return true;
    }

    internal Definition? CompileDynamicEncounter(string name, JsonElement groupsEl, out string? error)
    {
        List<string> entries = [];
        foreach (JsonElement g in groupsEl.EnumerateArray())
        {
            if (g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("character", out JsonElement mEl) || mEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string definitionId = mEl.GetString()!;
            string countExpr = g.TryGetProperty("count", out JsonElement cEl)
                ? (cEl.ValueKind == JsonValueKind.String ? cEl.GetString()! : cEl.GetRawText())
                : "1";
            List<string> fields =
            [
                $"\"character\":{JsonSerializer.Serialize(definitionId, CoreJsonContext.Default.String)}",
                $"\"count\":{JsonSerializer.Serialize(countExpr, CoreJsonContext.Default.String)}",
            ];
            if (g.TryGetProperty("group", out JsonElement grpEl) && grpEl.ValueKind == JsonValueKind.Number)
            {
                fields.Add($"\"group\":{grpEl.GetInt32()}");
            }

            if (g.TryGetProperty("row", out JsonElement rowEl) && rowEl.ValueKind == JsonValueKind.Number)
            {
                fields.Add($"\"row\":{rowEl.GetInt32()}");
            }

            if (g.TryGetProperty("level", out JsonElement lvlEl) && lvlEl.ValueKind == JsonValueKind.Number)
            {
                fields.Add($"\"level\":{lvlEl.GetInt32()}");
            }

            if (g.TryGetProperty("identified", out JsonElement idEl) && idEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                fields.Add($"\"identified\":{(idEl.GetBoolean() ? "true" : "false")}");
            }

            entries.Add("{" + string.Join(",", fields) + "}");
        }

        if (entries.Count == 0)
        {
            error = "no valid groups were supplied.";
            return null;
        }

        string encJson = $"{{\"type\":\"encounter\",\"id\":\"dynamic_encounter\",\"name\":{JsonSerializer.Serialize(name, CoreJsonContext.Default.String)},\"members\":[{string.Join(",", entries)}]}}";
        return Rules.CompileInlineDefinition("encounter", encJson, out error);
    }
}
