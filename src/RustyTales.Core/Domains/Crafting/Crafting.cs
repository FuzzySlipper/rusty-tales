using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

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

/// <summary>Recipes: which the party can make, and crafting or mixing one.</summary>
public sealed class Crafting(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Returns all recipes declared in the module set with live availability and craftability for <paramref name="member"/>.</summary>
    public IReadOnlyList<RecipeSummary> Recipes(int member = 1)
    {
        List<Definition> recipes = Rules.OfType(CraftingDomain.Recipe).ToList();
        if (recipes.Count == 0)
        {
            return [];
        }

        int selectedIndex = member >= 1 && member <= State.Party.Count ? member - 1 : 0;
        List<RecipeSummary> result = [];
        foreach (Definition recipe in recipes)
        {
            bool available = !recipe.Json.TryGetProperty("when", out _) || runner.IsTrue(recipe, "$.when");
            List<string> inputLabels = DescribeRecipeEntries(recipe, "inputs");
            List<string> outputLabels = DescribeRecipeEntries(recipe, "outputs");
            List<bool> byMember = State.Party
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
                Definition item = Rules.Reference(recipe, $"{path}.item");
                int count = entry.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
                labels.Add(count > 1 ? $"{count}x {item.Name}" : item.Name);
            }
            else if (entry.TryGetProperty("track", out _))
            {
                Definition track = Rules.Reference(recipe, $"{path}.track");
                string amount = entry.GetProperty("amount").ValueKind == JsonValueKind.String
                    ? entry.GetProperty("amount").GetString()!
                    : entry.GetProperty("amount").GetRawText();
                labels.Add($"{amount} {track.Name}");
            }

            index++;
        }

        return labels;
    }

    private Definition? FindRecipe(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        List<Definition> recipes = Rules.OfType(CraftingDomain.Recipe).ToList();
        if (recipes.FirstOrDefault(r =>
            string.Equals(r.Id, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r.QualifiedId, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r.Name, query, StringComparison.OrdinalIgnoreCase)) is Definition exact)
        {
            return exact;
        }

        static string StripPrefix(string text)
        {
            foreach (string prefix in (string[])["mix_", "craft_", "mix ", "craft "])
            {
                if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && text.Length > prefix.Length)
                {
                    return text[prefix.Length..].Trim();
                }
            }

            return text;
        }

        string normalized = query.Trim().Replace(' ', '_');
        List<Definition> strippedMatches = recipes.Where(r =>
            string.Equals(StripPrefix(r.Id), normalized, StringComparison.OrdinalIgnoreCase)
            || string.Equals(StripPrefix(r.Name), query.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (strippedMatches.Count == 1)
        {
            return strippedMatches[0];
        }

        List<Definition> prefixMatches = recipes.Where(r =>
            StripPrefix(r.Id).StartsWith(normalized, StringComparison.OrdinalIgnoreCase)
            || StripPrefix(r.Name).StartsWith(query.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return prefixMatches.Count == 1 ? prefixMatches[0] : null;
    }

    internal void ListRecipes(List<PlayFact> facts, DiceRoller? dice = null)
    {
        IReadOnlyList<RecipeSummary> recipes = Recipes();
        List<RecipeSummary> visible = recipes.Where(r => r.Available).ToList();
        if (visible.Count == 0)
        {
            if (dice is not null && Rules.Domains.HookPoints.Contains(RpgHooks.RecipesList))
            {
                int before = facts.Count;
                RecipesListAnswer? custom = runner.AskRecipesList(dice, facts);
                if (custom?.Text is string text && !string.IsNullOrWhiteSpace(text))
                {
                    facts.Add(new TextFact(text));
                    return;
                }

                if (facts.Count > before)
                {
                    return;
                }
            }

            facts.Add(new TextFact("No recipes are currently available."));
            return;
        }

        string lines = string.Join("; ", visible.Select(r =>
            $"{r.Name} ({r.Id}): {string.Join(" + ", r.Inputs)} -> {string.Join(" + ", r.Outputs)}{(r.CanCraft ? " [ready]" : " [missing inputs]")}"));
        facts.Add(new TextFact($"Recipes: {lines}."));
    }

    internal void Craft(string[] args, DiceRoller dice, List<PlayFact> facts)
    {
        if (args.Length == 0)
        {
            ListRecipes(facts, dice);
            return;
        }

        if (State.Party.Count == 0)
        {
            facts.Add(new RefusedFact("no party member is available to craft."));
            return;
        }

        int member = 1;
        string fullQuery = string.Join(" ", args).Trim();
        string query = fullQuery;
        if (args.Length >= 2 && FindRecipe(fullQuery) is null && CampaignRunner.TryResolveMemberToken(State.Party, args[0], out int parsedMember))
        {
            if (parsedMember < 1 || parsedMember > State.Party.Count)
            {
                facts.Add(new RefusedFact($"{parsedMember} is not an active party member; members are 1 to {State.Party.Count}."));
                return;
            }

            member = parsedMember;
            query = string.Join(" ", args[1..]).Trim();
        }
        else if (args.Length >= 2 && int.TryParse(args[0], out int rawNumber))
        {
            facts.Add(new RefusedFact($"{rawNumber} is not an active party member; members are 1 to {State.Party.Count}."));
            return;
        }

        Definition? recipe = FindRecipe(query);
        if (recipe is null)
        {
            facts.Add(new RefusedFact($"there is no recipe '{query}'. Use `recipes` to list available recipes."));
            return;
        }

        if (recipe.Json.TryGetProperty("when", out _) && !runner.IsTrue(recipe, "$.when"))
        {
            facts.Add(new RefusedFact($"cannot craft {recipe.Name} right now."));
            return;
        }

        Character crafter = State.Party[member - 1];
        if (!CheckRecipeInputs(recipe, crafter, dice, out string? missingReason))
        {
            facts.Add(new RefusedFact(missingReason!));
            return;
        }

        bool refundOnFailure = recipe.Json.TryGetProperty("refund_on_failure", out JsonElement refundEl) && refundEl.GetBoolean();
        if (recipe.Json.TryGetProperty("check", out _))
        {
            Definition check = Rules.Reference(recipe, "$.check");
            Creature creature = crafter.ToCreature();
            Evaluator evaluator = new(Rules, dice);
            CheckResult result = CampaignRunner.Located(recipe, "$.check", () => evaluator.Check(check, creature, null));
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
        Evaluator evaluator = new(Rules, dice);

        int index = 0;
        foreach (JsonElement entry in recipe.Json.GetProperty("inputs").EnumerateArray())
        {
            string path = $"$.inputs[{index}]";
            if (entry.TryGetProperty("item", out _))
            {
                Definition item = Rules.Reference(recipe, $"{path}.item");
                int count = entry.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
                neededItems[item] = neededItems.GetValueOrDefault(item) + count;
            }
            else if (entry.TryGetProperty("track", out _))
            {
                Definition track = Rules.Reference(recipe, $"{path}.track");
                decimal amount = CampaignRunner.Located(recipe, $"{path}.amount", () =>
                    evaluator.Evaluate(Rules.Expression(recipe, $"{path}.amount"), runner.Operations.Scope(creature)).Number);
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
                reason = $"{crafter.Name} needs {CampaignRunner.Fact(needed)} {track.Name.ToLowerInvariant()} (has {CampaignRunner.Fact(have)}).";
                return false;
            }
        }

        reason = null;
        return true;
    }

    private int CountPackCopies(Definition item)
    {
        int total = State.Inventory.Copies.Count(copy => copy.Item == item);
        foreach (Character character in State.Party)
        {
            total += character.Pack.Copies.Count(copy => copy.Item == item);
        }

        return total;
    }

    private void ConsumeRecipeInputs(Definition recipe, Character crafter, DiceRoller dice)
    {
        Creature creature = crafter.ToCreature();
        Evaluator evaluator = new(Rules, dice);
        int index = 0;
        foreach (JsonElement entry in recipe.Json.GetProperty("inputs").EnumerateArray())
        {
            string path = $"$.inputs[{index}]";
            if (entry.TryGetProperty("item", out _))
            {
                Definition item = Rules.Reference(recipe, $"{path}.item");
                int remaining = entry.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
                remaining = RemoveFromPack(State.Inventory, item, remaining);
                foreach (Character member in State.Party)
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
                Definition track = Rules.Reference(recipe, $"{path}.track");
                decimal amount = CampaignRunner.Located(recipe, $"{path}.amount", () =>
                    evaluator.Evaluate(Rules.Expression(recipe, $"{path}.amount"), runner.Operations.Scope(creature)).Number);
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
        Evaluator evaluator = new(Rules, dice);
        PackRules packRules = PackRules.Of(State.Campaign, State.Domains);
        Pack destination = packRules.Shared ? State.Inventory : crafter.Pack;

        int index = 0;
        foreach (JsonElement entry in recipe.Json.GetProperty("outputs").EnumerateArray())
        {
            string path = $"$.outputs[{index}]";
            if (entry.TryGetProperty("item", out _))
            {
                Definition item = Rules.Reference(recipe, $"{path}.item");
                int count = entry.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
                ItemCopy baseCopy = ItemCopy.Default(item);
                if (entry.TryGetProperty("charges", out JsonElement chEl))
                {
                    baseCopy = baseCopy.WithCharges(chEl.GetInt32());
                }

                for (int c = 0; c < count; c++)
                {
                    destination.Add(baseCopy);
                }

                granted.Add(count > 1 ? $"{count}x {item.Name}" : item.Name);
            }
            else if (entry.TryGetProperty("track", out _))
            {
                Definition track = Rules.Reference(recipe, $"{path}.track");
                decimal amount = CampaignRunner.Located(recipe, $"{path}.amount", () =>
                    evaluator.Evaluate(Rules.Expression(recipe, $"{path}.amount"), runner.Operations.Scope(creature)).Number);
                if (amount > 0 && crafter.Tracks.TryGetValue(track.Id, out TrackValue? tv))
                {
                    decimal current = tv.Current ?? tv.Max ?? 0m;
                    decimal updated = tv.Max is decimal max ? Math.Min(max, current + amount) : current + amount;
                    tv.Current = updated;
                    granted.Add($"+{CampaignRunner.Fact(amount)} {track.Name.ToLowerInvariant()}");
                }
            }

            index++;
        }

        return granted;
    }
}
