using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// Crafting: the recipe definition type and its checks, the craft operation and can_craft query for any character,
/// and the craft, mix and recipes commands for the player's party.
/// </summary>
public sealed class CraftingDomain : ITalesDomain
{
    /// <summary>A recipe: items and track pools in, items and track pools out.</summary>
    public static DefinitionType Recipe { get; } = new(
        "recipe",
        "A declarative multi-ingredient crafting or reagent-mixing recipe: consumes items and/or character track pools and produces items and/or restores track pools, with optional guard and check. Anyone can make one: the player's party with `mix <recipe>` and `craft <recipe>`, and any character with the script operation craft (can_craft says beforehand whether it would work, and why not).",
        [
            new("name", new TextKind(), true, "Display name, for example \"Mix Fireball\" or \"Brew Healing Salve\"."),
            new("description", new TextKind(), false, "Optional description shown in the crafting list."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; recipe is available only while true."),
            new("requires", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "What the crafter has to be, for example \"self.smithing >= 40\". Anyone else is refused."),
            new("requires_text", new TextKind(), false, "What someone who doesn't meet requires is told, for example \"This takes a trained smith.\""),
            new("tools", new ListKind(new ReferenceKind("item")), false, "Items the crafter must have at hand and doesn't use up: worn or held, or in a place supplies come from."),
            new("check", new ReferenceKind("check"), false, "Optional ruleset check rolled by the crafter, who gets the practice when it names a skill."),
            new("refund_on_failure", new BooleanKind(), false, "If true, a failed check does not consume inputs (default false)."),
            new("inputs", new ListKind(new ObjectKind(
            [
                new("item", new ReferenceKind("item"), false, "Item to use up, from the places supplies come from (give item or track)."),
                new("count", new IntegerKind(), false, "How many copies of item to consume; positive whole number (defaults to 1)."),
                new("track", new ReferenceKind("track"), false, "Character track pool to spend from the crafter (give item or track)."),
                new("amount", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Amount of track to spend (required with track)."),
            ])), true, "Required inputs consumed when crafting."),
            new("outputs", new ListKind(new ObjectKind(
            [
                new("item", new ReferenceKind("item"), false, "Item produced, into the crafter's pack unless craft names another place (give item or track)."),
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

    public string Description => "Crafting: recipes, and anyone making one from named places and their own tracks.";

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(Recipe);
        domain.ReadCheck(Recipe.Name, null, "recipe.inputs", (definition, report) => CheckNotEmpty(definition, "inputs", report));
        domain.ReadCheck(Recipe.Name, null, "recipe.outputs", (definition, report) => CheckNotEmpty(definition, "outputs", report));
        domain.ReadCheck(Recipe.Name, null, "recipe.entry", CheckEntries);
        domain.ScriptOperation(new ScriptOperation(CraftOperation, (context, json) => SharedOperation.Refused(CraftBy(CampaignContext.Of(context), json))));
        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            "",
            "can_craft",
            "Whether a character could make a recipe now from the places named, as the craft operation takes them, why not, and what it would use. Changes nothing and rolls nothing.",
            "const plan = can_craft({ character: smith, recipe: \"mine:hinge\", from: [`character:${smith}`, `party:${crew}`] }); if (!plan.possible) say(plan.reason);",
            [
                new("work", new ScriptRecordType(
                [
                    new("character", ScriptPrimitiveType.String),
                    new("recipe", ScriptPrimitiveType.String),
                    new("from", new ScriptListType(ScriptPrimitiveType.String, Nullable: true)),
                    new("to", new ScriptPrimitiveType(ScriptPrimitive.String, Nullable: true)),
                ])),
            ],
            ScriptField.RecordOf("plan", PlanInfo, "Whether it can be done, and what it takes."),
            (context, args) => PlanOf(CampaignContext.Of(context), args[0])));
        domain.EventPoint(RpgHooks.CraftFinished);
        domain.Command(new CraftCommand("craft"));
        domain.Command(new CraftCommand("mix"));
        domain.Command(new RecipesCommand());
        const string craftingSliceType = "{ recipes: { id: string; qualified_id: string; name: string; description: string | null; available: boolean; can_craft: boolean; can_craft_by_member: boolean[]; has_check: boolean; inputs: string[]; outputs: string[] }[] }";
        domain.ProjectionSlice(new ProjectionSlice("crafting", ProjectCrafting, craftingSliceType));
    }

    private const string Places = "\"character:<id>\" (what they carry, not what they wear), \"party:<id>\" (what a party carries in common), \"object:<id>\" or \"object:<area>@<id>\", \"floor:<x>,<y>\", \"vault\" or \"pack\" (the player's packs)";

    private static readonly DefinitionType CraftOperation = new(
        "craft",
        "A character makes a recipe. It rolls the recipe's check with their stats and conditions, takes track costs from them and gives them the practice. Items come only from the places named, so nothing else is touched. A refusal says why and changes nothing; a failed check is an outcome, reported like a success by craft.finished.",
        [
            new("character", new TextKind(), true, "ID of whoever makes it."),
            new("recipe", new ReferenceKind("recipe"), true, "The recipe."),
            new("from", new ListKind(new TextKind()), false, $"The places its items may come from, tried in this order: {Places}. Without it, what they carry, and for one of the player's characters what the party carries too."),
            new("to", new TextKind(), false, "The place what is made goes to, named like those in from. Without it, their own pack, or the shared one for the player's party. There must be room for all of it before anything is used up."),
        ],
        """{ "op": "craft", "character": "tale.forge.smith", "recipe": "tale:hinge", "from": ["character:tale.forge.smith", "party:tale.crew"] }""");

    private static readonly ScriptRecord ItemInfo = new(
        "CraftItemNeed",
        "An item a recipe takes.",
        [
            new("item", ExprType.Text, "Qualified item ID."),
            new("needed", ExprType.Number, "How many it takes."),
            new("have", ExprType.Number, "How many are at hand."),
            new("tool", ExprType.Boolean, "Whether it is a tool, which isn't used up."),
        ]);

    private static readonly ScriptRecord TrackInfo = new(
        "CraftTrackNeed",
        "A track a recipe spends from whoever makes it.",
        [
            new("track", ExprType.Text, "Qualified track ID."),
            new("needed", ExprType.Number, "How much it takes."),
            new("have", ExprType.Number, "How much they have."),
        ]);

    private static readonly ScriptRecord PlanInfo = new(
        "CraftPlan",
        "Whether a character could make a recipe, and what it takes.",
        [
            new("possible", ExprType.Boolean, "Whether craft would go ahead. A check can still fail then."),
            new("reason", ExprType.Text, "Why it wouldn't, or null.", Nullable: true),
            new("check", ExprType.Text, "Qualified ID of the check it rolls, or null.", Nullable: true),
            ScriptField.RecordOf("items", ItemInfo, "The items it takes.", list: true),
            ScriptField.RecordOf("tracks", TrackInfo, "The tracks it spends from them.", list: true),
        ]);

    private static string? CraftBy(CampaignContext campaign, JsonElement json)
    {
        (Character crafter, Definition recipe) = Work(campaign, "craft", json);
        Crafting crafting = campaign.Runner.Crafting;
        string? problem = null;
        List<ItemSource>? supplies = From(json) is List<string> from ? crafting.Supplies(crafter, from, out problem) : crafting.SuppliesOf(crafter);
        problem ??= crafting.Craft(crafter, recipe, supplies!, json.OptionalText("to"), campaign.Dice, campaign.FactSink);
        return problem is null ? null : $"craft: {problem}";
    }

    private static ScriptArg PlanOf(CampaignContext campaign, JsonElement work)
    {
        (Character crafter, Definition recipe) = Work(campaign, "can_craft", work);
        Crafting crafting = campaign.Runner.Crafting;
        string? problem = null;
        List<ItemSource>? supplies = From(work) is List<string> from ? crafting.Supplies(crafter, from, out problem) : crafting.SuppliesOf(crafter);
        CraftPlan plan = crafting.Plan(crafter, recipe, supplies ?? [], null);
        problem ??= plan.Problem ?? crafting.WhyNoRoom(crafter, recipe, work.OptionalText("to"));
        return ScriptArg.Record(
            ("possible", ScriptArg.Of(problem is null)),
            ("reason", problem is null ? ScriptArg.Null : ScriptArg.Of(problem)),
            ("check", recipe.Json.TryGetProperty("check", out _) ? ScriptArg.Of(campaign.Rules.Reference(recipe, "$.check").QualifiedId) : ScriptArg.Null),
            ("items", ScriptArg.Records(plan.Items.Select(need => (IReadOnlyList<(string, ScriptArg)>)[("item", ScriptArg.Of(need.Item.QualifiedId)), ("needed", ScriptArg.Of(need.Needed)), ("have", ScriptArg.Of(need.Have)), ("tool", ScriptArg.Of(need.Tool))]))),
            ("tracks", ScriptArg.Records(plan.Tracks.Select(cost => (IReadOnlyList<(string, ScriptArg)>)[("track", ScriptArg.Of(cost.Track.QualifiedId)), ("needed", ScriptArg.Of(cost.Needed)), ("have", ScriptArg.Of(cost.Have))]))));
    }

    private static (Character Crafter, Definition Recipe) Work(CampaignContext campaign, string call, JsonElement json)
    {
        string id = json.GetProperty("character").GetString()!;
        Character crafter = campaign.Campaign.Characters.AllCharacters.Find(id) ?? throw new ScriptValueException($"{call}: no character has the ID '{id}'.");
        return (crafter, campaign.Rules.Find(Recipe, json.GetProperty("recipe").GetString()!, out string? unknown) ?? throw new ScriptValueException($"{call}: {unknown}"));
    }

    private static List<string>? From(JsonElement json) =>
        json.TryGetProperty("from", out JsonElement from) && from.ValueKind == JsonValueKind.Array ? [.. from.EnumerateArray().Select(place => place.GetString()!)] : null;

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
