using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Systemic;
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

/// <summary>An item a recipe needs: how many copies, how many are at hand, and whether it is a tool, which isn't used up.</summary>
internal sealed record CraftItem(Definition Item, int Needed, int Have, bool Tool);

/// <summary>A track a recipe spends from whoever makes it, and what they have.</summary>
internal sealed record CraftTrack(Definition Track, decimal Needed, decimal Have);

/// <summary>What <paramref name="Crafter"/> would use to make <paramref name="Recipe"/>, and why they can't, or null when they can.</summary>
internal sealed record CraftPlan(Definition Recipe, Character Crafter, string? Problem, IReadOnlyList<CraftItem> Items, IReadOnlyList<CraftTrack> Tracks);

/// <summary>
/// Recipes: who can make one from which places, and making it. Anyone can craft. What it takes of them, and the practice
/// it gives, is the crafter's; items come only from the places named.
/// </summary>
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
                .Select(partyMember => available && Plan(partyMember, recipe, SuppliesOf(partyMember), null).Problem is null)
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

        Character crafter = State.Party[member - 1];
        if (Craft(crafter, recipe, SuppliesOf(crafter), null, dice, facts) is string refused)
        {
            facts.Add(new RefusedFact(refused));
        }
    }

    /// <summary>
    /// Where <paramref name="crafter"/> takes supplies from when nobody says: what they carry, and for one of the
    /// player's characters also what the rest of the party does.
    /// </summary>
    internal List<ItemSource> SuppliesOf(Character crafter) =>
        Supplies(crafter, State.Party.Contains(crafter) ? ["pack", .. State.Party.Select(member => $"character:{member.Id}")] : [$"character:{crafter.Id}"], out _)!;

    /// <summary>The places <paramref name="from"/> names, each once whatever it is called, or null and why one of them isn't there.</summary>
    internal List<ItemSource>? Supplies(Character crafter, IEnumerable<string> from, out string? problem)
    {
        // "pack" is the player's packs, which can also be named one by one.
        IEnumerable<string> places = from.SelectMany(place => !place.Equals("pack", StringComparison.OrdinalIgnoreCase) ? [place]
            : runner.Packs.Shared ? [$"party:{State.Characters.Id}"]
            : State.Party.Select(member => $"character:{member.Id}"));
        Definition area = AreaOf(crafter);
        List<ItemSource> supplies = [];
        foreach (string place in places)
        {
            List<PlayFact> refused = [];
            if (!ItemPlaces.TryFindSource(runner, area, null, place, refused, out ItemSource source))
            {
                problem = Reason(refused);
                return null;
            }

            if (!supplies.Any(known => known.Holder.Equals(source.Holder)))
            {
                supplies.Add(source);
            }
        }

        problem = null;
        return supplies;
    }

    /// <summary>The area <paramref name="crafter"/> is in, or the player's when they are on no map.</summary>
    private Definition AreaOf(Character crafter) =>
        Whereabouts.Of(new CampaignContext(runner, null, []), crafter) is Whereabouts at && Rules.Find(DefinitionTypes.Area, at.Area, out _) is Definition area ? area : State.Area;

    private static string Reason(List<PlayFact> refused) => refused.OfType<RefusedFact>().Last().Reason;

    /// <summary>What it would take <paramref name="crafter"/> to make <paramref name="recipe"/> from <paramref name="supplies"/>. Changes nothing.</summary>
    internal CraftPlan Plan(Character crafter, Definition recipe, IReadOnlyList<ItemSource> supplies, DiceRoller? dice)
    {
        Dictionary<Definition, int> items = [];
        Dictionary<Definition, decimal> tracks = [];
        Creature creature = crafter.ToCreature();
        Scope scope = runner.Operations.Scope(creature);
        Evaluator evaluator = new(Rules, dice);
        foreach ((JsonElement entry, string path) in Entries(recipe, "inputs"))
        {
            if (entry.TryGetProperty("item", out _))
            {
                Definition item = Rules.Reference(recipe, $"{path}.item");
                items[item] = items.GetValueOrDefault(item) + CountOf(entry);
            }
            else if (AmountOf(recipe, path, evaluator, scope) is > 0 and decimal amount)
            {
                Definition track = Rules.Reference(recipe, $"{path}.track");
                tracks[track] = tracks.GetValueOrDefault(track) + amount;
            }
        }

        List<CraftItem> needs = [.. items.Select(need => new CraftItem(need.Key, need.Value, supplies.Sum(source => CountIn(source.Copies(), need.Key)), Tool: false))];
        foreach (Definition tool in Entries(recipe, "tools").Select(entry => Rules.Reference(recipe, entry.Path)))
        {
            // A tool worn or held is at hand wherever supplies come from.
            int have = supplies.Sum(source => CountIn(source.Copies(), tool)) - items.GetValueOrDefault(tool) + CountIn(crafter.Equipment.Copies, tool);
            needs.Add(new CraftItem(tool, 1, Math.Max(0, have), Tool: true));
        }

        List<CraftTrack> costs = [.. tracks.Select(cost => new CraftTrack(cost.Key, cost.Value, crafter.Tracks.TryGetValue(cost.Key.Id, out TrackValue? value) ? value.Current ?? value.Max ?? 0m : 0m))];
        string? problem = null;
        if (recipe.Json.TryGetProperty("when", out _) && !runner.IsTrue(recipe, "$.when"))
        {
            problem = $"cannot craft {recipe.Name} right now.";
        }
        else if (crafter.HasVitals && Combat.DefeatedRule.Holds(Rules, crafter))
        {
            problem = $"{crafter.Name} is down.";
        }
        else if (recipe.Json.TryGetProperty("requires", out _)
            && !CampaignRunner.Located(recipe, "$.requires", () => evaluator.Evaluate(Rules.Expression(recipe, "$.requires"), scope).Boolean))
        {
            problem = recipe.Json.OptionalText("requires_text") ?? $"{crafter.Name} can't make {recipe.Name}.";
        }
        else if (needs.Find(need => need.Have < need.Needed) is CraftItem missing)
        {
            problem = missing.Tool ? $"{crafter.Name} needs {missing.Item.Name} to work with." : $"need {missing.Needed}x {missing.Item.Name} (have {missing.Have}).";
        }
        else if (costs.Find(cost => cost.Have < cost.Needed) is CraftTrack low)
        {
            problem = $"{crafter.Name} needs {CampaignRunner.Fact(low.Needed)} {low.Track.Name.ToLowerInvariant()} (has {CampaignRunner.Fact(low.Have)}).";
        }

        return new CraftPlan(recipe, crafter, problem, needs, costs);
    }

    /// <summary>
    /// <paramref name="crafter"/> makes <paramref name="recipe"/> from <paramref name="supplies"/>: rolls its check, uses
    /// up what it takes, and puts what comes of it at <paramref name="to"/> or in their pack. Returns why it can't be
    /// done, having changed nothing. A failed check is an outcome, not a refusal.
    /// </summary>
    internal string? Craft(Character crafter, Definition recipe, IReadOnlyList<ItemSource> supplies, string? to, DiceRoller dice, List<PlayFact> facts)
    {
        CraftPlan plan = Plan(crafter, recipe, supplies, dice);
        if (plan.Problem is not null)
        {
            return plan.Problem;
        }

        List<ItemCopy> made = CopiesOf(recipe);
        if (RoomFor(crafter, made, to, out ItemDestination? destination) is string full)
        {
            return full;
        }

        List<PlayFact> refused = [];

        int member = State.Party.IndexOf(crafter) + 1;
        bool succeeded = true;
        if (recipe.Json.TryGetProperty("check", out _))
        {
            Definition check = Rules.Reference(recipe, "$.check");
            CheckResult result = CampaignRunner.Located(recipe, "$.check", () => new Evaluator(Rules, dice).Check(check, crafter.ToCreature(), null));
            facts.Add(new SceneCheckFact(member, crafter.Name, check.Name, result));
            succeeded = result.Success;
            if (check.Json.OptionalText("skill") is string skill)
            {
                runner.PartyStatus.RecordSkillPractice(crafter, skill, succeeded, dice, facts);
            }
        }

        bool spends = succeeded || !(recipe.Json.TryGetProperty("refund_on_failure", out JsonElement refund) && refund.GetBoolean());
        List<Supply> used = spends ? [.. plan.Items.Where(need => !need.Tool).SelectMany(need => Choose(supplies, need.Item, need.Needed))] : [];
        if (succeeded && destination is ItemDestination place)
        {
            // The room for it was found with the supplies still in place, so it goes in before they are used up.
            foreach (ItemCopy copy in made)
            {
                place.TryAdd(copy, refused);
            }
        }

        if (spends)
        {
            foreach (Supply supply in used)
            {
                UseUp(supply, crafter);
            }

            foreach (CraftTrack cost in plan.Tracks)
            {
                crafter.Tracks[cost.Track.Id].Current = Math.Max(0m, cost.Have - cost.Needed);
            }
        }

        List<(Definition Track, decimal Amount)> restored = succeeded ? Restore(crafter, recipe, dice) : [];
        if (!succeeded)
        {
            made.Clear();
        }
        else if (destination is null)
        {
            foreach (ItemCopy copy in made)
            {
                PutInPack(crafter, copy);
            }
        }

        SystemicDomain.MarkClockIndexDirty(State);
        foreach (Definition floor in supplies.Select(source => source.FloorArea).Append(destination?.FloorArea).OfType<Definition>().Distinct())
        {
            runner.Puzzles.SyncWeightedTriggers(floor, dice, facts);
        }

        string summary = succeeded
            ? string.Join(", ", DescribeMade(recipe, restored)) + "."
            : spends ? "check failed (inputs lost)." : "check failed (inputs kept).";
        facts.Add(new CraftFact(recipe.Name, member, crafter.Name, succeeded, summary) { Character = crafter.Id });
        if (recipe.Json.OptionalText(succeeded ? "text" : "failure_text") is string told)
        {
            facts.Add(new TextFact(told));
        }

        new CampaignContext(runner, dice, facts).Raise(RpgHooks.CraftFinished, new CraftFinishedRaised(
            crafter.Id,
            recipe.QualifiedId,
            succeeded,
            spends ? [.. plan.Items.Where(need => !need.Tool).Select(need => (need.Item.QualifiedId, (decimal)need.Needed))] : [],
            spends ? [.. plan.Tracks.Select(cost => (cost.Track.QualifiedId, cost.Needed))] : [],
            [.. made.GroupBy(copy => copy.Item).Select(copies => (copies.Key.QualifiedId, (decimal)copies.Count()))],
            [.. restored.Select(entry => (entry.Track.QualifiedId, entry.Amount))],
            State.Clock.PresentMs));
        return null;
    }

    private static IEnumerable<(JsonElement Entry, string Path)> Entries(Definition recipe, string field) =>
        recipe.Json.TryGetProperty(field, out JsonElement list) ? list.EnumerateArray().Select((entry, index) => (entry, $"$.{field}[{index}]")) : [];

    private static int CountOf(JsonElement entry) => entry.TryGetProperty("count", out JsonElement count) ? count.GetInt32() : 1;

    private decimal AmountOf(Definition recipe, string path, Evaluator evaluator, Scope scope) =>
        CampaignRunner.Located(recipe, $"{path}.amount", () => evaluator.Evaluate(Rules.Expression(recipe, $"{path}.amount"), scope).Number);

    private static int CountIn(IEnumerable<ItemCopy> copies, Definition item) => copies.Where(copy => copy.Item == item).Sum(copy => copy.Count);

    /// <summary>A copy to use up, or as many of its stack as <paramref name="Count"/>.</summary>
    private readonly record struct Supply(ItemSource Source, ItemCopy Copy, int Count);

    /// <summary>What to use up for <paramref name="count"/> of <paramref name="item"/>, from the first place that has it on.</summary>
    private static List<Supply> Choose(IReadOnlyList<ItemSource> supplies, Definition item, int count)
    {
        List<Supply> chosen = [];
        foreach (ItemSource source in supplies)
        {
            foreach (ItemCopy copy in source.Copies().Where(copy => copy.Item == item))
            {
                if (count <= 0)
                {
                    return chosen;
                }

                chosen.Add(new Supply(source, copy, Math.Min(count, copy.Count)));
                count -= copy.Count;
            }
        }

        return chosen;
    }

    /// <summary>Takes <paramref name="supply"/> away. The rest of a stack stays where it was.</summary>
    private void UseUp(Supply supply, Character crafter)
    {
        runner.ItemMoves.Note(supply.Copy, "consumed", crafter);
        int left = supply.Copy.Count - supply.Count;
        supply.Source.Swap(supply.Copy, left > 0 ? supply.Copy.WithCount(left) : null);
    }

    /// <summary>The copies of items <paramref name="recipe"/> makes.</summary>
    private List<ItemCopy> CopiesOf(Definition recipe)
    {
        List<ItemCopy> made = [];
        foreach ((JsonElement entry, string path) in Entries(recipe, "outputs").Where(output => output.Entry.TryGetProperty("item", out _)))
        {
            for (int number = 0; number < CountOf(entry); number++)
            {
                ItemCopy copy = ItemCopy.Default(Rules.Reference(recipe, $"{path}.item"));
                made.Add(entry.TryGetProperty("charges", out JsonElement charges) ? copy.WithCharges(charges.GetInt32()) : copy);
            }
        }

        return made;
    }

    /// <summary>Why what <paramref name="recipe"/> makes can't go to <paramref name="to"/>, or null when it can.</summary>
    internal string? WhyNoRoom(Character crafter, Definition recipe, string? to) => RoomFor(crafter, CopiesOf(recipe), to, out _);

    private string? RoomFor(Character crafter, List<ItemCopy> made, string? to, out ItemDestination? destination)
    {
        destination = null;
        if (to is null)
        {
            return null;
        }

        List<PlayFact> refused = [];
        if (!ItemPlaces.TryFindDestination(runner, AreaOf(crafter), null, to, refused, out ItemDestination place)
            || !place.CanAccept(made, refused))
        {
            return Reason(refused);
        }

        destination = place;
        return null;
    }

    private void PutInPack(Character crafter, ItemCopy copy)
    {
        if (State.Party.Contains(crafter))
        {
            runner.Packs.Stow(State, copy, crafter);
        }
        else
        {
            crafter.Pack.AddRect(copy, runner.Packs.Columns, runner.Packs.Spaces);
        }
    }

    /// <summary>Gives <paramref name="crafter"/> what <paramref name="recipe"/> adds to their tracks, up to each one's maximum.</summary>
    private List<(Definition Track, decimal Amount)> Restore(Character crafter, Definition recipe, DiceRoller dice)
    {
        List<(Definition, decimal)> restored = [];
        Evaluator evaluator = new(Rules, dice);
        foreach ((JsonElement entry, string path) in Entries(recipe, "outputs"))
        {
            if (!entry.TryGetProperty("track", out _))
            {
                continue;
            }

            Definition track = Rules.Reference(recipe, $"{path}.track");
            decimal amount = AmountOf(recipe, path, evaluator, runner.Operations.Scope(crafter.ToCreature()));
            if (amount > 0 && crafter.Tracks.TryGetValue(track.Id, out TrackValue? value))
            {
                decimal current = value.Current ?? value.Max ?? 0m;
                value.Current = value.Max is decimal max ? Math.Max(current, Math.Min(max, current + amount)) : current + amount;
                restored.Add((track, value.Current.Value - current));
            }
        }

        return restored;
    }

    private List<string> DescribeMade(Definition recipe, List<(Definition Track, decimal Amount)> restored)
    {
        List<string> made = [];
        foreach ((JsonElement entry, string path) in Entries(recipe, "outputs").Where(output => output.Entry.TryGetProperty("item", out _)))
        {
            Definition item = Rules.Reference(recipe, $"{path}.item");
            made.Add(CountOf(entry) > 1 ? $"{CountOf(entry)}x {item.Name}" : item.Name);
        }

        made.AddRange(restored.Select(entry => $"+{CampaignRunner.Fact(entry.Amount)} {entry.Track.Name.ToLowerInvariant()}"));
        return made;
    }
}
