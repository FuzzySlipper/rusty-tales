using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;

namespace RustyTales.Cli;

/// <summary>
/// What a loaded module set uses (a party, spells, voxels, tactics, ...), and
/// which operations, script queries and projection slices only matter to a
/// set that uses it: <c>tales schema --module</c> leaves out the rest. A name
/// without an entry is always shown.
/// </summary>
internal sealed class ModuleUse
{
    /// <summary>What an operation needs before <c>tales schema --module</c> lists it.</summary>
    public static readonly IReadOnlyDictionary<string, Func<ModuleUse, bool>> OperationNeeds = new Dictionary<string, Func<ModuleUse, bool>>(StringComparer.Ordinal)
    {
        ["inscribe_spell"] = use => use.Spells,
        ["alter_level"] = use => use.Party && use.Classes,
        ["alter_stat"] = use => use.Party && use.Stats,
        ["set_stat"] = use => use.Party && use.Stats,
        ["damage"] = use => use.Party && use.Tracks,
        ["heal"] = use => use.Party && use.Tracks,
        ["set_track"] = use => use.Party && use.Tracks,
        ["apply_condition"] = use => use.Conditions,
        ["remove_condition"] = use => use.Conditions,
        ["clear_conditions"] = use => use.Conditions,
        ["check"] = use => use.Checks,
        ["set_character_tag"] = use => use.Party,
        ["set_palette"] = use => use.Party,
        ["give_item"] = use => use.Items,
        ["take_item"] = use => use.Items,
        ["transfer_item"] = use => use.Items,
        ["copy_item"] = use => use.Items,
        ["enchant_item"] = use => use.Items,
        ["set_item_state"] = use => use.Items,
        ["identify"] = use => use.Items,
        ["uncurse"] = use => use.Items,
        ["clear_inventory"] = use => use.Items,
        ["give_currency"] = use => use.Party && use.Currencies,
        ["take_currency"] = use => use.Party && use.Currencies,
        ["buy_offer"] = use => use.EventKinds.Contains("shop"),
        ["sell_item"] = use => use.EventKinds.Contains("shop"),
        ["raise_skill"] = use => use.Party && use.Skills,
        ["teach_skill"] = use => use.Party && use.Skills,
        ["grant_skill_points"] = use => use.Party && use.Skills,
        ["start_action"] = use => use.Tactics,
        ["interrupt_action"] = use => use.Tactics,
        ["step_body"] = use => use.Tactics,
        ["spawn_body"] = use => use.Tactics,
        ["set_tactics_pacing"] = use => use.Tactics,
        ["set_voxels"] = use => use.Voxels,
        ["carve_voxels"] = use => use.Voxels,
        ["sculpt_voxels"] = use => use.Voxels,
        ["set_door_surface"] = use => use.Voxels,
        ["set_place_door"] = use => use.PlaceMesh,
        ["set_place_switch"] = use => use.PlaceMesh,
        ["set_place_light"] = use => use.PlaceMesh,
        ["tween_object"] = use => use.PlaceMesh || use.Voxels,
        ["grant_vision"] = use => use.Spells || use.Party,
        ["set_transport"] = use => use.Transports,
        ["move_roaming_party"] = use => use.RoamingParties,
        ["set_roaming_state"] = use => use.RoamingParties,
        ["set_speaker_attitude"] = use => use.Actors,
        ["unlock_topic"] = use => use.Actors,
    };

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
        Classes = rules.OfType(DefinitionTypes.Class).Any() || rules.OfType(DefinitionTypes.Advancement).Any();
        Stats = rules.OfType(DefinitionTypes.Attribute).Any() || rules.OfType(DefinitionTypes.Derived).Any();
        Tracks = rules.OfType(DefinitionTypes.Track).Any();
        Conditions = rules.OfType(DefinitionTypes.Condition).Any();
        Checks = rules.OfType(DefinitionTypes.Check).Any();
        Skills = rules.OfType(SkillsDomain.SkillType).Any();
        Recipes = rules.OfType(CraftingDomain.Recipe).Any();
        Transports = rules.OfType(DefinitionTypes.Transport).Any();
        Combats = rules.OfType(DefinitionTypes.Combat).Any() || rules.OfType(DefinitionTypes.Monster).Any();
        Tactics = rules.OfType(TacticsTypes.Tactics).Any();
        RoamingParties = campaign?.Json.TryGetProperty("roaming_parties", out _) == true;
        Actors = AnyArea("actors");
        Voxels = AnyArea("voxels");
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

    public bool Classes { get; }

    public bool Stats { get; }

    public bool Tracks { get; }

    public bool Conditions { get; }

    public bool Checks { get; }

    public bool Skills { get; }

    public bool Recipes { get; }

    public bool Transports { get; }

    public bool Combats { get; }

    public bool Tactics { get; }

    public bool RoamingParties { get; }

    public bool Actors { get; }

    public bool Voxels { get; }

    public bool PlaceMesh { get; }

    public bool Tilemaps { get; }

    public bool Continuous { get; }

    public bool Grid { get; }

    public IReadOnlySet<string> EventKinds { get; }

    /// <summary>Whether the set has what <paramref name="needs"/> says <paramref name="name"/> needs.</summary>
    public bool Meets(IReadOnlyDictionary<string, Func<ModuleUse, bool>> needs, string name) =>
        !needs.TryGetValue(name, out Func<ModuleUse, bool>? met) || met(this);
}
