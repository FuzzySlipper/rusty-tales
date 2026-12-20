using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Crafting: the recipe definition type and its checks, and the craft, mix
/// and recipes commands over the party's pack and tracks.
/// </summary>
public sealed class CraftingDomain : ITalesDomain
{
    /// <summary>A recipe: items and track pools in, items and track pools out.</summary>
    public static DefinitionType Recipe { get; } = new(
        "recipe",
        "A declarative multi-ingredient crafting or reagent-mixing recipe: consumes items and/or character track pools and produces items and/or restores track pools, with optional guard and check. Used by `mix <recipe>` and `craft <recipe>`.",
        [
            new("name", new TextKind(), true, "Display name, for example \"Mix Fireball\" or \"Brew Healing Salve\"."),
            new("description", new TextKind(), false, "Optional description shown in the crafting list."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; recipe is available only while true."),
            new("check", new ReferenceKind("check"), false, "Optional ruleset check rolled by the crafter."),
            new("refund_on_failure", new BooleanKind(), false, "If true, a failed check does not consume inputs (default false)."),
            new("inputs", new ListKind(new ObjectKind(
            [
                new("item", new ReferenceKind("item"), false, "Item to consume from party inventory (give item or track)."),
                new("count", new IntegerKind(), false, "How many copies of item to consume; positive whole number (defaults to 1)."),
                new("track", new ReferenceKind("track"), false, "Character track pool to spend from the crafter (give item or track)."),
                new("amount", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Amount of track to spend (required with track)."),
            ])), true, "Required inputs consumed when crafting."),
            new("outputs", new ListKind(new ObjectKind(
            [
                new("item", new ReferenceKind("item"), false, "Item produced into party inventory (give item or track)."),
                new("count", new IntegerKind(), false, "How many copies of item to produce; positive whole number (defaults to 1)."),
                new("charges", new IntegerKind(), false, "Optional explicit charge count on each produced item copy."),
                new("track", new ReferenceKind("track"), false, "Character track pool to restore/add on the crafter (give item or track)."),
                new("amount", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Amount to add to track (required with track; clamped to track max)."),
            ])), true, "Outputs granted on success."),
            new("text", new TextKind(), false, "Optional success narration."),
            new("failure_text", new TextKind(), false, "Optional narration when the optional check fails."),
        ],
        """
        {
          "type": "recipe",
          "id": "mix_fireball",
          "name": "Mix Fireball",
          "inputs": [
            { "item": "reagent_ash", "count": 1 },
            { "item": "reagent_pearl", "count": 1 }
          ],
          "outputs": [
            { "item": "fireball_mixture", "count": 1 }
          ],
          "text": "The reagents flare briefly and settle into a glowing vial."
        }
        """);

    public string Id => "crafting";

    public string Description => "Crafting: recipes, and crafting or mixing one from the party's pack and a member's tracks.";

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(Recipe);
        domain.ReadCheck(Recipe.Name, null, "recipe.inputs", (definition, report) => CheckNotEmpty(definition, "inputs", report));
        domain.ReadCheck(Recipe.Name, null, "recipe.outputs", (definition, report) => CheckNotEmpty(definition, "outputs", report));
        domain.ReadCheck(Recipe.Name, null, "recipe.entry", CheckEntries);
        domain.Command(new CraftCommand("craft"));
        domain.Command(new CraftCommand("mix"));
        domain.Command(new RecipesCommand());
        const string craftingSliceType = "{ recipes: { id: string; qualified_id: string; name: string; description: string | null; available: boolean; can_craft: boolean; can_craft_by_member: boolean[]; has_check: boolean; inputs: string[]; outputs: string[] }[] }";
        domain.ProjectionSlice(new ProjectionSlice("crafting", ProjectCrafting, craftingSliceType));
    }

    private static System.Text.Json.Nodes.JsonNode ProjectCrafting(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        System.Text.Json.Nodes.JsonArray recipes = [];
        foreach (RecipeSummary r in campaign.Runner.Crafting.Recipes())
        {
            recipes.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = r.Id,
                ["qualified_id"] = r.QualifiedId,
                ["name"] = r.Name,
                ["description"] = r.Description,
                ["available"] = r.Available,
                ["can_craft"] = r.CanCraft,
                ["can_craft_by_member"] = new System.Text.Json.Nodes.JsonArray(r.CanCraftByMember.Select(v => (System.Text.Json.Nodes.JsonNode)v).ToArray()),
                ["has_check"] = r.HasCheck,
                ["inputs"] = new System.Text.Json.Nodes.JsonArray(r.Inputs.Select(i => (System.Text.Json.Nodes.JsonNode)i).ToArray()),
                ["outputs"] = new System.Text.Json.Nodes.JsonArray(r.Outputs.Select(o => (System.Text.Json.Nodes.JsonNode)o).ToArray()),
            });
        }

        return new System.Text.Json.Nodes.JsonObject
        {
            ["recipes"] = recipes,
        };
    }

    private static void CheckNotEmpty(IDefinition definition, string field, Action<string, string> report)
    {
        if (definition.Json.GetProperty(field).GetArrayLength() == 0)
        {
            report($"$.{field}", $"A recipe needs at least one {(field == "inputs" ? "input" : "output")} in \"{field}\".");
        }
    }

    private static void CheckEntries(IDefinition definition, Action<string, string> report)
    {
        CheckEntries(definition.Json.GetProperty("inputs"), "$.inputs", isOutput: false, report);
        CheckEntries(definition.Json.GetProperty("outputs"), "$.outputs", isOutput: true, report);
    }

    private static void CheckEntries(JsonElement entries, string listPath, bool isOutput, Action<string, string> report)
    {
        int index = 0;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            string path = $"{listPath}[{index}]";
            bool hasItem = entry.TryGetProperty("item", out _);
            bool hasTrack = entry.TryGetProperty("track", out _);
            if (hasItem == hasTrack)
            {
                report(path, "Each recipe entry needs exactly one of \"item\" or \"track\".");
            }
            else if (hasItem)
            {
                if (entry.TryGetProperty("amount", out _))
                {
                    report($"{path}.amount", "\"amount\" applies to a track entry; use \"count\" for an item entry.");
                }

                if (entry.TryGetProperty("count", out JsonElement countEl) && countEl.GetInt32() < 1)
                {
                    report($"{path}.count", "Item count must be at least 1.");
                }

                if (isOutput && entry.TryGetProperty("charges", out JsonElement chargesEl) && chargesEl.GetInt32() < 1)
                {
                    report($"{path}.charges", "Output item charges must be at least 1.");
                }
            }
            else
            {
                if (!entry.TryGetProperty("amount", out _))
                {
                    report(path, "A track recipe entry needs \"amount\".");
                }

                if (entry.TryGetProperty("count", out _))
                {
                    report($"{path}.count", "\"count\" applies to an item entry; use \"amount\" for a track entry.");
                }

                if (isOutput && entry.TryGetProperty("charges", out _))
                {
                    report($"{path}.charges", "\"charges\" applies only to an item output.");
                }
            }

            index++;
        }
    }

    private sealed class CraftCommand(string verb) : Command<string[]>
    {
        public override string Verb => verb;

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => [verb, $"{verb} <recipe>", $"{verb} <member> <recipe>"];

        public override string Description => verb == "mix"
            ? "Mixes a recipe, as craft does; with no recipe, lists the recipes."
            : "Crafts a recipe by its id or name, by the first member or the one named; with no recipe, lists the recipes.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string[] payload)
        {
            payload = words.Skip(1).ToArray();
            return true;
        }

        public override void Run(DomainContext context, string[] payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Crafting.Craft(payload, context.Dice, campaign.FactSink);
        }
    }

    private sealed class RecipesCommand : Command<bool>
    {
        public override string Verb => "recipes";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["recipes"];

        public override string Description => "Lists the recipes available now, and whether the party has their inputs.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Crafting.ListRecipes(campaign.FactSink, context.Dice);
        }
    }
}
