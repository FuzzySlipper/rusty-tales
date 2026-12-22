using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;

namespace RustyTales.Cli;

/// <summary>
/// What a loaded module set uses (a party, spells, voxels, tactics, ...), and
/// which script queries and projection slices only matter to a set that uses
/// it: <c>tales schema --module</c> leaves out the rest. A name without an
/// entry is always shown, and so is every operation: what one acts on can
/// come from a script or a prefab as well as from a definition.
/// </summary>
internal sealed class ModuleUse
{
    /// <summary>What a script query needs.</summary>
    public static readonly IReadOnlyDictionary<string, Func<ModuleUse, bool>> QueryNeeds = new Dictionary<string, Func<ModuleUse, bool>>(StringComparer.Ordinal)
    {
        ["party"] = use => use.Party,
        ["items_in"] = use => use.Items,
        ["item_at"] = use => use.Items,
        ["shop_offers"] = use => use.EventKinds.Contains("shop"),
        ["shop_session"] = use => use.EventKinds.Contains("shop"),
        ["tactics"] = use => use.Tactics,
        ["formation"] = use => use.Tactics,
        ["board_groups"] = use => use.Grid,
        ["area_objects"] = use => use.Grid,
    };

    /// <summary>What a projection slice needs, unless a script view reads it.</summary>
    public static readonly IReadOnlyDictionary<string, Func<ModuleUse, bool>> SliceNeeds = new Dictionary<string, Func<ModuleUse, bool>>(StringComparer.Ordinal)
    {
        ["board"] = use => use.Grid,
        ["continuous"] = use => use.Continuous,
        ["place_mesh"] = use => use.PlaceMesh,
        ["crafting"] = use => use.Recipes,
        ["party"] = use => use.Party,
        ["pack"] = use => use.Party && use.Items,
        ["balances"] = use => use.Party && use.Currencies,
        ["shop"] = use => use.EventKinds.Contains("shop"),
        ["temple"] = use => use.EventKinds.Contains("temple"),
        ["training"] = use => use.EventKinds.Contains("training"),
        ["reclassClasses"] = use => use.EventKinds.Contains("training"),
        ["tavern"] = use => use.EventKinds.Contains("tavern"),
        ["strandedHere"] = use => use.EventKinds.Contains("tavern"),
        ["vault"] = use => use.EventKinds.Contains("vault"),
        ["travel_service"] = use => use.EventKinds.Contains("travel_service"),
        ["tactics"] = use => use.Tactics,
        ["formation"] = use => use.Tactics,
    };

    public ModuleUse(RuleSet rules)
    {
        Definition? campaign = rules.OfType(DefinitionTypes.Campaign).FirstOrDefault();
        List<Definition> areas = rules.OfType(DefinitionTypes.Area).ToList();
        bool AnyArea(string field) => areas.Any(area => area.Json.TryGetProperty(field, out _));

        Party = campaign is not null
            ? PartyDomain.SizeOf(campaign).Max > 0
            : rules.OfType(DefinitionTypes.Class).Any() || rules.OfType(DefinitionTypes.Race).Any() || rules.OfType(DefinitionTypes.Npc).Any();
        Items = rules.OfType(DefinitionTypes.Item).Any();
        Currencies = rules.OfType(DefinitionTypes.Currency).Any();
        Spells = rules.OfType(DefinitionTypes.Spell).Any();
        Recipes = rules.OfType(CraftingDomain.Recipe).Any();
        Combats = rules.OfType(DefinitionTypes.Combat).Any() || rules.OfType(DefinitionTypes.Monster).Any();
        Tactics = rules.OfType(TacticsTypes.Tactics).Any();
        PlaceMesh = AnyArea("place_mesh");
        Tilemaps = AnyArea("tilemap");
        Continuous = AnyArea("continuous");
        Grid = areas.Count == 0 || areas.Any(area => !area.Json.TryGetProperty("continuous", out _));
        EventKinds = rules.OfType(DefinitionTypes.Event)
            .Select(definition => definition.Json.TryGetProperty("kind", out JsonElement kind) ? kind.GetString() : null)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
    }

    public bool Party { get; }

    public bool Items { get; }

    public bool Currencies { get; }

    public bool Spells { get; }

    public bool Recipes { get; }

    public bool Combats { get; }

    public bool Tactics { get; }

    public bool PlaceMesh { get; }

    public bool Tilemaps { get; }

    public bool Continuous { get; }

    public bool Grid { get; }

    public IReadOnlySet<string> EventKinds { get; }

    /// <summary>Whether the set has what <paramref name="needs"/> says <paramref name="name"/> needs.</summary>
    public bool Meets(IReadOnlyDictionary<string, Func<ModuleUse, bool>> needs, string name) =>
        !needs.TryGetValue(name, out Func<ModuleUse, bool>? met) || met(this);
}
