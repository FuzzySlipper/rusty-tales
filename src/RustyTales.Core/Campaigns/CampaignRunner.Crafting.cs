using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Expressions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Campaigns;

/// <summary>Projected summary of one crafting/mixing recipe for the party.</summary>
public sealed record RecipeSummary(
    string Id,
    string QualifiedId,
    string Name,
    string? Description,
    bool Available,
    bool CanCraft,
    bool HasCheck,
    IReadOnlyList<string> Inputs,
    IReadOnlyList<string> Outputs,
    IReadOnlyList<bool> CanCraftByMember);

public sealed partial class CampaignRunner
{
    /// <summary>Runs periodic <c>step_events</c> declared on the current area and campaign.</summary>
    private bool RunPeriodicStepEvents(DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.ElapsedSteps <= 0 || _state.Ended || IsAwaitingInput())
        {
            return false;
        }

        bool ran = RunPeriodicStepEventsOn(_state.Area, dice, facts);
        if (!_state.Ended && !IsAwaitingInput())
        {
            ran |= RunPeriodicStepEventsOn(_state.Campaign, dice, facts);
        }

        return ran;
    }

    private bool RunPeriodicStepEventsOn(Definition owner, DiceRoller dice, List<PlayFact> facts)
    {
        if (!owner.Json.TryGetProperty("step_events", out JsonElement stepEvents))
        {
            return false;
        }

        bool ran = false;
        int index = 0;
        foreach (JsonElement entry in stepEvents.EnumerateArray())
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            string path = $"$.step_events[{index}]";
            int every = entry.GetProperty("every").GetInt32();
            if (_state.ElapsedSteps % every == 0
                && (!entry.TryGetProperty("when", out _) || IsTrue(owner, $"{path}.when")))
            {
                RunChain(_rules.Reference(owner, $"{path}.event"), dice, facts);
                ran = true;
            }

            index++;
        }

        return ran;
    }

    /// <summary>Checks puzzle-room floor <c>triggers</c> declared on the current area at the party's coordinates.</summary>
    private bool TriggerAreaFloorTriggers(DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.Ended || IsAwaitingInput() || !_state.Area.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return false;
        }

        Definition area = _state.Area;
        int px = _state.X;
        int py = _state.Y;
        string facingName = Facings.Name(_state.Facing);
        bool ranEvent = false;

        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            if (_state.Ended || IsAwaitingInput() || _state.Area != area || _state.X != px || _state.Y != py)
            {
                break;
            }

            if (trigger.TryGetProperty("interact", out JsonElement interactEl) && interactEl.GetBoolean())
            {
                index++;
                continue;
            }

            string path = $"$.triggers[{index}]";
            JsonElement at = trigger.GetProperty("at");
            if (at[0].GetInt32() != px || at[1].GetInt32() != py)
            {
                index++;
                continue;
            }

            if (trigger.TryGetProperty("facing", out JsonElement trigFacing) && trigFacing.GetString() != facingName)
            {
                index++;
                continue;
            }

            if (trigger.TryGetProperty("when", out _) && !IsTrue(area, $"{path}.when"))
            {
                index++;
                continue;
            }

            bool once = !trigger.TryGetProperty("once", out JsonElement onceEl) || onceEl.GetBoolean();
            if (once)
            {
                string key = $"{area.QualifiedId}@trigger:{index}";
                if (!_state.Fired.Add(key))
                {
                    index++;
                    continue;
                }
            }

            if (ApplyFloorTrigger(area, trigger, path, dice, facts))
            {
                ranEvent = true;
            }

            index++;
        }

        return ranEvent;
    }

    private bool ApplyFloorTrigger(Definition area, JsonElement trigger, string path, DiceRoller dice, List<PlayFact> facts)
    {
        if (trigger.TryGetProperty("text", out JsonElement textEl))
        {
            facts.Add(new TextFact(textEl.GetString()!));
        }

        if (trigger.TryGetProperty("open", out JsonElement doorEl))
        {
            OpenByEvent(area, doorEl.GetString()!, facts);
        }

        if (trigger.TryGetProperty("open_cells", out JsonElement openCells))
        {
            foreach (JsonElement cell in openCells.EnumerateArray())
            {
                int cx = cell[0].GetInt32();
                int cy = cell[1].GetInt32();
                string cellKey = _state.CellKey(area, cx, cy);
                _state.ClosedCells.Remove(cellKey);
                _state.OpenedCells.Add(cellKey);
            }
        }

        if (trigger.TryGetProperty("close_cells", out JsonElement closeCells))
        {
            foreach (JsonElement cell in closeCells.EnumerateArray())
            {
                int cx = cell[0].GetInt32();
                int cy = cell[1].GetInt32();
                string cellKey = _state.CellKey(area, cx, cy);
                _state.OpenedCells.Remove(cellKey);
                if (IsTilemapCellConditional(area, cx, cy) || IsTilemapCellPassableWithoutOverrides(area, cx, cy))
                {
                    _state.ClosedCells.Add(cellKey);
                }
            }
        }

        if (trigger.TryGetProperty("toggle_cells", out JsonElement toggleCells))
        {
            foreach (JsonElement cell in toggleCells.EnumerateArray())
            {
                int cx = cell[0].GetInt32();
                int cy = cell[1].GetInt32();
                string cellKey = _state.CellKey(area, cx, cy);
                bool conditional = IsTilemapCellConditional(area, cx, cy);
                bool defaultPassable = IsTilemapCellPassableWithoutOverrides(area, cx, cy);
                bool currentlyOpen = !_state.ClosedCells.Contains(cellKey)
                    && (_state.OpenedCells.Contains(cellKey) || defaultPassable);
                if (currentlyOpen)
                {
                    _state.OpenedCells.Remove(cellKey);
                    if (conditional || defaultPassable)
                    {
                        _state.ClosedCells.Add(cellKey);
                    }
                }
                else
                {
                    _state.ClosedCells.Remove(cellKey);
                    if (conditional || !defaultPassable)
                    {
                        _state.OpenedCells.Add(cellKey);
                    }
                }
            }
        }

        if (trigger.TryGetProperty("set", out JsonElement setMap))
        {
            foreach (JsonProperty prop in setMap.EnumerateObject())
            {
                string valuePath = $"{path}.set.{prop.Name}";
                Definition variable = _rules.Reference(area, valuePath);
                Value value = Evaluate(area, valuePath, dice);
                bool areaScoped = variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area";
                if (areaScoped)
                {
                    _state.ValuesFor(area)[variable.Id] = value;
                }
                else
                {
                    _state.Variables[variable.Id] = value;
                }

                facts.Add(new VariableFact(variable.Id, value));
            }
        }

        if (trigger.TryGetProperty("event", out _))
        {
            RunChain(_rules.Reference(area, $"{path}.event"), dice, facts);
            return true;
        }

        return false;
    }

    /// <summary>Returns all recipes declared in the module set with live availability and craftability for <paramref name="member"/>.</summary>
    public IReadOnlyList<RecipeSummary> AvailableRecipes(int member = 1)
    {
        List<Definition> recipes = _rules.OfType(DefinitionTypes.Recipe).ToList();
        if (recipes.Count == 0)
        {
            return [];
        }

        int selectedIndex = member >= 1 && member <= _state.Party.Count ? member - 1 : 0;
        List<RecipeSummary> result = [];
        foreach (Definition recipe in recipes)
        {
            bool available = !recipe.Json.TryGetProperty("when", out _) || IsTrue(recipe, "$.when");
            List<string> inputLabels = DescribeRecipeEntries(recipe, "inputs");
            List<string> outputLabels = DescribeRecipeEntries(recipe, "outputs");
            List<bool> byMember = _state.Party
                .Select(partyMember => available && CheckRecipeInputs(recipe, partyMember, dice: null, out _))
                .ToList();
            bool canCraft = selectedIndex < byMember.Count && byMember[selectedIndex];
            result.Add(new RecipeSummary(
                recipe.Id,
                recipe.QualifiedId,
                recipe.Name,
                recipe.Json.TryGetProperty("description", out JsonElement desc) ? desc.GetString() : null,
                available,
                canCraft,
                recipe.Json.TryGetProperty("check", out _),
                inputLabels,
                outputLabels,
                byMember));
        }

        return result;
    }

    private List<string> DescribeRecipeEntries(Definition recipe, string field)
    {
        List<string> labels = [];
        int index = 0;
        foreach (JsonElement entry in recipe.Json.GetProperty(field).EnumerateArray())
        {
            string path = $"$.{field}[{index}]";
            if (entry.TryGetProperty("item", out _))
            {
                Definition item = _rules.Reference(recipe, $"{path}.item");
                int count = entry.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
                labels.Add(count > 1 ? $"{count}x {item.Name}" : item.Name);
            }
            else if (entry.TryGetProperty("track", out _))
            {
                Definition track = _rules.Reference(recipe, $"{path}.track");
                string amount = entry.GetProperty("amount").ValueKind == JsonValueKind.String
                    ? entry.GetProperty("amount").GetString()!
                    : entry.GetProperty("amount").GetRawText();
                labels.Add($"{amount} {track.Name}");
            }

            index++;
        }

        return labels;
    }

    private void ListRecipes(List<PlayFact> facts)
    {
        IReadOnlyList<RecipeSummary> recipes = AvailableRecipes();
        List<RecipeSummary> visible = recipes.Where(r => r.Available).ToList();
        if (visible.Count == 0)
        {
            facts.Add(new TextFact("No recipes are currently available."));
            return;
        }

        string lines = string.Join("; ", visible.Select(r =>
            $"{r.Name} ({r.Id}): {string.Join(" + ", r.Inputs)} -> {string.Join(" + ", r.Outputs)}{(r.CanCraft ? " [ready]" : " [missing inputs]")}"));
        facts.Add(new TextFact($"Recipes: {lines}."));
    }

    private void Craft(string[] args, DiceRoller dice, List<PlayFact> facts)
    {
        if (args.Length == 0)
        {
            ListRecipes(facts);
            return;
        }

        if (_state.Party.Count == 0)
        {
            facts.Add(new RefusedFact("no party member is available to craft."));
            return;
        }

        int member = 1;
        string query;
        if (args.Length >= 2 && int.TryParse(args[0], out int parsedMember))
        {
            if (parsedMember < 1 || parsedMember > _state.Party.Count)
            {
                facts.Add(new RefusedFact($"{parsedMember} is not an active party member; members are 1 to {_state.Party.Count}."));
                return;
            }

            member = parsedMember;
            query = string.Join(" ", args[1..]).Trim();
        }
        else
        {
            query = string.Join(" ", args).Trim();
        }

        Definition? recipe = _rules.OfType(DefinitionTypes.Recipe).FirstOrDefault(r =>
            string.Equals(r.Id, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r.QualifiedId, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r.Name, query, StringComparison.OrdinalIgnoreCase));
        if (recipe is null)
        {
            facts.Add(new RefusedFact($"there is no recipe '{query}'. Use `recipes` to list available recipes."));
            return;
        }

        if (recipe.Json.TryGetProperty("when", out _) && !IsTrue(recipe, "$.when"))
        {
            facts.Add(new RefusedFact($"cannot craft {recipe.Name} right now."));
            return;
        }

        Character crafter = _state.Party[member - 1];
        if (!CheckRecipeInputs(recipe, crafter, dice, out string? missingReason))
        {
            facts.Add(new RefusedFact(missingReason!));
            return;
        }

        bool refundOnFailure = recipe.Json.TryGetProperty("refund_on_failure", out JsonElement refundEl) && refundEl.GetBoolean();
        if (recipe.Json.TryGetProperty("check", out _))
        {
            Definition check = _rules.Reference(recipe, "$.check");
            Creature creature = crafter.ToCreature();
            Evaluator evaluator = new(_rules, dice);
            CheckResult result = Located(recipe, "$.check", () => evaluator.Check(check, creature, null));
            facts.Add(new SceneCheckFact(member, crafter.Name, check.Name, result));
            if (!result.Success)
            {
                if (!refundOnFailure)
                {
                    ConsumeRecipeInputs(recipe, crafter, dice);
                }

                string failSummary = refundOnFailure ? "check failed (inputs kept)." : "check failed (inputs lost).";
                facts.Add(new CraftFact(recipe.Name, member, crafter.Name, false, failSummary));
                if (recipe.Json.TryGetProperty("failure_text", out JsonElement failText))
                {
                    facts.Add(new TextFact(failText.GetString()!));
                }

                return;
            }
        }

        ConsumeRecipeInputs(recipe, crafter, dice);
        List<string> granted = GrantRecipeOutputs(recipe, crafter, dice);
        facts.Add(new CraftFact(recipe.Name, member, crafter.Name, true, string.Join(", ", granted) + "."));
        if (recipe.Json.TryGetProperty("text", out JsonElement successText))
        {
            facts.Add(new TextFact(successText.GetString()!));
        }
    }

    private bool CheckRecipeInputs(Definition recipe, Character crafter, DiceRoller? dice, out string? reason)
    {
        Dictionary<Definition, int> neededItems = [];
        Dictionary<Definition, decimal> neededTracks = [];
        Creature creature = crafter.ToCreature();
        Evaluator evaluator = new(_rules, dice);

        int index = 0;
        foreach (JsonElement entry in recipe.Json.GetProperty("inputs").EnumerateArray())
        {
            string path = $"$.inputs[{index}]";
            if (entry.TryGetProperty("item", out _))
            {
                Definition item = _rules.Reference(recipe, $"{path}.item");
                int count = entry.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
                neededItems[item] = neededItems.GetValueOrDefault(item) + count;
            }
            else if (entry.TryGetProperty("track", out _))
            {
                Definition track = _rules.Reference(recipe, $"{path}.track");
                decimal amount = Located(recipe, $"{path}.amount", () =>
                    evaluator.Evaluate(_rules.Expression(recipe, $"{path}.amount"), SceneScope(creature)).Number);
                if (amount > 0)
                {
                    neededTracks[track] = neededTracks.GetValueOrDefault(track) + amount;
                }
            }

            index++;
        }

        foreach ((Definition item, int needed) in neededItems)
        {
            int have = CountPackCopies(item);
            if (have < needed)
            {
                reason = $"need {needed}x {item.Name} (party has {have}).";
                return false;
            }
        }

        foreach ((Definition track, decimal needed) in neededTracks)
        {
            decimal have = crafter.Tracks.TryGetValue(track.Id, out TrackValue? tv) ? (tv.Current ?? tv.Max ?? 0m) : 0m;
            if (have < needed)
            {
                reason = $"{crafter.Name} needs {Fact(needed)} {track.Name.ToLowerInvariant()} (has {Fact(have)}).";
                return false;
            }
        }

        reason = null;
        return true;
    }

    private int CountPackCopies(Definition item)
    {
        int total = _state.Inventory.Copies.Count(copy => copy.Item == item);
        foreach (Character character in _state.Party)
        {
            total += character.Pack.Copies.Count(copy => copy.Item == item);
        }

        return total;
    }

    private void ConsumeRecipeInputs(Definition recipe, Character crafter, DiceRoller dice)
    {
        Creature creature = crafter.ToCreature();
        Evaluator evaluator = new(_rules, dice);
        int index = 0;
        foreach (JsonElement entry in recipe.Json.GetProperty("inputs").EnumerateArray())
        {
            string path = $"$.inputs[{index}]";
            if (entry.TryGetProperty("item", out _))
            {
                Definition item = _rules.Reference(recipe, $"{path}.item");
                int remaining = entry.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
                remaining = RemoveFromPack(_state.Inventory, item, remaining);
                foreach (Character member in _state.Party)
                {
                    if (remaining <= 0)
                    {
                        break;
                    }

                    remaining = RemoveFromPack(member.Pack, item, remaining);
                }
            }
            else if (entry.TryGetProperty("track", out _))
            {
                Definition track = _rules.Reference(recipe, $"{path}.track");
                decimal amount = Located(recipe, $"{path}.amount", () =>
                    evaluator.Evaluate(_rules.Expression(recipe, $"{path}.amount"), SceneScope(creature)).Number);
                if (amount > 0 && crafter.Tracks.TryGetValue(track.Id, out TrackValue? tv))
                {
                    decimal current = tv.Current ?? tv.Max ?? 0m;
                    tv.Current = Math.Max(0m, current - amount);
                }
            }

            index++;
        }
    }

    private static int RemoveFromPack(Pack pack, Definition item, int count)
    {
        while (count > 0 && pack.Remove(item))
        {
            count--;
        }

        return count;
    }

    private List<string> GrantRecipeOutputs(Definition recipe, Character crafter, DiceRoller dice)
    {
        List<string> granted = [];
        Creature creature = crafter.ToCreature();
        Evaluator evaluator = new(_rules, dice);
        PackRules packRules = PackRules.Of(_state.Campaign);
        Pack destination = packRules.Shared ? _state.Inventory : crafter.Pack;

        int index = 0;
        foreach (JsonElement entry in recipe.Json.GetProperty("outputs").EnumerateArray())
        {
            string path = $"$.outputs[{index}]";
            if (entry.TryGetProperty("item", out _))
            {
                Definition item = _rules.Reference(recipe, $"{path}.item");
                int count = entry.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
                ItemCopy baseCopy = ItemCopy.Default(item) with { Identified = true };
                if (entry.TryGetProperty("charges", out JsonElement chEl))
                {
                    baseCopy = baseCopy with { Charges = chEl.GetInt32() };
                }

                for (int c = 0; c < count; c++)
                {
                    destination.Add(baseCopy);
                }

                granted.Add(count > 1 ? $"{count}x {item.Name}" : item.Name);
            }
            else if (entry.TryGetProperty("track", out _))
            {
                Definition track = _rules.Reference(recipe, $"{path}.track");
                decimal amount = Located(recipe, $"{path}.amount", () =>
                    evaluator.Evaluate(_rules.Expression(recipe, $"{path}.amount"), SceneScope(creature)).Number);
                if (amount > 0 && crafter.Tracks.TryGetValue(track.Id, out TrackValue? tv))
                {
                    decimal current = tv.Current ?? tv.Max ?? 0m;
                    decimal updated = tv.Max is decimal max ? Math.Min(max, current + amount) : current + amount;
                    tv.Current = updated;
                    granted.Add($"+{Fact(amount)} {track.Name.ToLowerInvariant()}");
                }
            }

            index++;
        }

        return granted;
    }
}
