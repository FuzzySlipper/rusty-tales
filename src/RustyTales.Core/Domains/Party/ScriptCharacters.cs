using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Core.Domains;

/// <summary>A script created a character with <c>create_character</c>.</summary>
public sealed record CharacterCreatedFact(string Character, string Name, string Definition, bool Silent = false) : PlayFact
{
    public override string Kind => "character_created";

    public override bool TraceOnly => Silent;

    public override string Describe() => $"{Name} ({Character}) now exists.";

    public override (string Key, object Value)? Details => ("character", new { id = Character, name = Name, definition = Definition });
}

/// <summary>
/// What scripts read of the campaign's characters, one field at a time, and how they create one.
/// A fight changes the character's own tracks and conditions, so a read during one is current.
/// </summary>
internal sealed class ScriptCharacters : ICharacterDirectory
{
    private static readonly ScriptRecord Gauge = new(
        "CharacterGauge",
        "A track or pool: its value now and at most.",
        [
            new("current", ExprType.Number, "Current value."),
            new("max", ExprType.Number, "Maximum value."),
        ]);

    private static readonly ScriptRecord Condition = new(
        "CharacterCondition",
        "One active condition held by a character, with its effective numeric values and remaining combat rounds.",
        [
            new("id", ExprType.Text, "Qualified condition ID (module:id).", Of: "condition"),
            new("local_id", ExprType.Text, "Condition ID without its module."),
            new("name", ExprType.Text, "Condition display name."),
            new("values", ExprType.Number, "Effective numeric values (applied values over declared condition defaults).", Map: true),
            new("turns_left", ExprType.Number, "Remaining holder turns in combat when duration was given in rounds, or null.", Nullable: true),
        ]);

    private static readonly ScriptRecord Skill = new(
        "CharacterSkill",
        "A ranked skill.",
        [
            new("level", ExprType.Number, "Skill level."),
            new("tier", ExprType.Number, "Mastery tier (1 is the lowest)."),
        ]);

    private static readonly ScriptRecord ClassLevel = new(
        "CharacterClassLevel",
        "One of a character's classes and the level it has in it.",
        [
            new("id", ExprType.Text, "Qualified class ID."),
            new("local_id", ExprType.Text, "Class ID without its module."),
            new("name", ExprType.Text, "Class name."),
            new("level", ExprType.Number, "Level in this class."),
        ]);

    private static readonly ScriptRecord FieldSpell = new(
        "CharacterFieldSpell",
        "A spell the character can cast outside combat.",
        [
            new("id", ExprType.Text, "Qualified spell ID."),
            new("name", ExprType.Text, "Spell name."),
            new("target", ExprType.Text, "What it targets."),
            new("can_cast", ExprType.Boolean, "Whether it can be cast now."),
            new("reason", ExprType.Text, "Why it can't be cast, or null.", Nullable: true),
            new("power_min", ExprType.Number, "Minimum selectable cast power level (>= 1)."),
            new("power_max", ExprType.Number, "Maximum selectable cast power level for this caster (>= 1)."),
            new("power_default", ExprType.Number, "Default cast power level when power is omitted."),
        ]);

    internal static readonly ScriptRecord Position = new(
        "CharacterPosition",
        "Where a character is.",
        [
            new("area", ExprType.Text, "Qualified area ID."),
            new("x", ExprType.Number, "Cell X coordinate."),
            new("y", ExprType.Number, "Cell Y coordinate."),
            new("facing", ExprType.Text, "Facing, or null when it has none.", Nullable: true),
        ]);

    internal static readonly ScriptRecord Director = new(
        "GroupDirector",
        "The group of a simulation that says where someone goes (the claim operation).",
        [
            new("simulation", ExprType.Text, "The simulation, as <module>:<name>."),
            new("group", ExprType.Text, "The group's ID."),
            new("timers", ExprType.Text, "\"run\", or \"hold\" while the timers of their conditions wait."),
        ]);

    internal static ScriptArg DirectorRecord(GroupState group, GroupClaim claim) => ScriptArg.Record(
        ("simulation", ScriptArg.Of(group.Simulation)),
        ("group", ScriptArg.Of(group.Id)),
        ("timers", ScriptArg.Of(claim.Hold ? "hold" : "run")));

    public static DefinitionType CreateCharacter { get; } = new(
        "create_character",
        "Creates a character either from a character definition or directly from bespoke overrides (name, race, class/classes, features, attributes, stat_bonuses, traits, tags, portrait, age) for custom module-driven character creation. When definition and key are given, its ID matches character_id(definition, key) and a key can be used once per definition; omitting key assigns a fresh never-reused runtime ID. By default it starts in no party, where position or else its definition says (on no map without either), or set join_party / wait_in_roster to place it in the player's party or reserve roster. An ID that was ever used is refused.",
        [
            new("definition", new ReferenceKind("character"), false, "Optional character definition to clone. Omit to build a fresh character directly from name/race/class/attributes."),
            new("key", new TextKind(), false, "Optional key telling it from others made from the same definition (lowercase letters, digits, underscores and hyphens, starting with a letter). Omit to assign a fresh runtime ID."),
            new("name", new TextKind(), false, "Display name (required when definition is omitted; otherwise overrides the definition's name)."),
            new("race", new ReferenceKind("race"), false, "Optional race overriding the definition's race."),
            new("class", new ReferenceKind("class"), false, "Optional level-1 class replacing the definition's starting levels."),
            new("classes", new ListKind(new ReferenceKind("class")), false, "Optional starting classes (for multi-class characters); alternative to single class."),
            new("features", new ListKind(new ReferenceKind("feature")), false, "Optional starting features to grant when building without a definition."),
            new("attributes", new MapKind(new StatKind(true), new NumberKind()), false, "Optional initial attribute scores overriding the definition's stats."),
            new("stat_bonuses", new MapKind(new StatKind(false), new NumberKind()), false, "Optional initial persistent numeric derived-stat bonuses."),
            new("traits", new MapKind(new TextKind(), new TextKind()), false, "Optional initial first-class character traits (for example { \"gender\": \"female\" })."),
            new("tags", new ListKind(new TextKind()), false, "Optional initial tags added to the character."),
            new("portrait", new ReferenceKind("asset", "picture"), false, "Optional portrait asset overriding the definition's portrait."),
            new("age", new IntegerKind(), false, "Optional nonnegative age in years."),
            new("join_party", new BooleanKind(), false, "When true, adds the created character directly to the player's active party (enforcing campaign.party.max)."),
            new("wait_in_roster", new BooleanKind(), false, "When true, places the created character in the campaign's reserve roster (mutually exclusive with join_party)."),
            new("position", new OrNullKind(Placing.Kind), false, "Where it starts, as set_position takes it, instead of where its definition says."),
            new("data", new CharacterDataKind(), false, "This module's data to attach, by name, as set_character_data takes it. Every value is checked before anyone is created."),
            new("behaviors", BehaviorAttachmentKinds.List, false, "Module behaviors attached to it, whose owners include \"character\": [{ \"id\": \"<module>:<behavior>\", \"config\": { ... } }]. Their start handlers run at once."),
            new("silent", new BooleanKind(), false, "When true, keeps the creation fact out of ordinary player text (it stays in traces and verbose output)."),
        ],
        """{ "op": "create_character", "definition": "rules:porter", "key": "reed_house", "data": { "person": { "household": "reed" } } }""");

    public static void Register(DomainRegistration domain)
    {
        domain.CharacterDirectory(new ScriptCharacters());
        domain.CharacterView(new CharacterView("vitals", "CharacterVitals", "Health, other tracks and pools, and conditions. In a fight these are the fight's current values.",
        [
            Field(MapOf("tracks", Gauge, "Tracks by ID, such as tracks[\"hp\"]?.current."), (_, character) =>
                Map(character.Tracks, track => Reading(track.Current ?? 0m, track.Max ?? 0m))),
            Field(MapOf("pools", Gauge, "Resource pools by ID."), (_, character) =>
                Map(character.Pools, pool => Reading(pool.Current, pool.Max))),
            Field(new("conditions", ExprType.Text, "Qualified IDs of its active conditions.", List: true), (campaign, character) =>
                ScriptArg.List(ActiveConditionsOf(campaign, character).Definitions.Select(condition => condition.QualifiedId))),
            Field(ScriptField.SchemaOf("condition_values", new ScriptMapType(new ScriptMapType(ScriptPrimitiveType.Number)), "Effective numeric values of its active conditions, keyed by qualified condition ID (module:id) -> value name -> number."), (campaign, character) =>
                ScriptArg.Record(ActiveConditionsOf(campaign, character).Entries
                    .OrderBy(entry => entry.Condition.QualifiedId, StringComparer.Ordinal)
                    .Select(entry => (entry.Condition.QualifiedId, Map(EffectiveConditionValues(entry), ScriptArg.Of)))
                    .ToArray())),
            Field(ScriptField.RecordOf("active_conditions", Condition, "Active conditions with their IDs, display names, effective numeric values, and remaining combat turns.", list: true), (campaign, character) =>
                ScriptArg.Records(ActiveConditionsOf(campaign, character).Entries.Select(entry => (IReadOnlyList<(string, ScriptArg)>)
                [
                    ("id", ScriptArg.Of(entry.Condition.QualifiedId)),
                    ("local_id", ScriptArg.Of(entry.Condition.Id)),
                    ("name", ScriptArg.Of(string.IsNullOrWhiteSpace(entry.Condition.Name) ? entry.Condition.QualifiedId : entry.Condition.Name)),
                    ("values", Map(EffectiveConditionValues(entry), ScriptArg.Of)),
                    ("turns_left", entry.TurnsLeft is decimal turnsLeft ? ScriptArg.Of(turnsLeft) : ScriptArg.Null),
                ]))),
            Field(new("down", ExprType.Boolean, "Whether it is defeated and can't act."), (campaign, character) =>
                ScriptArg.Of(Fighter(campaign, character)?.Defeated ?? RpgScriptReads.IsMemberDown(campaign, character))),
            Field(new("dead", ExprType.Boolean, "Whether it is dead: down, and past healing until a revive operation."), (_, character) => ScriptArg.Of(character.Durable.Dead)),
        ], Always));
        domain.CharacterView(new CharacterView("stats", "CharacterStats", "Race, age, attributes, derived values and ranked skills.",
        [
            Field(new("race_id", ExprType.Text, "Qualified race ID, or null.", Nullable: true), (_, character) => TextOrNull(character.Race?.QualifiedId)),
            Field(new("age", ExprType.Number, "Age in years, or 0 when the ruleset keeps none."), (_, character) => ScriptArg.Of(character.Age)),
            Field(NumberMap("attributes", "Attribute scores by ID."), (_, character) => Map(character.Attributes, value => ScriptArg.Of(value))),
            Field(ScriptField.ScalarMap("derived", "The ruleset's derived values by ID. One that needs a fight or dice is left out."), Derived),
            Field(MapOf("skills", Skill, "Ranked skills by ID."), (_, character) =>
                Map(character.RankedSkills, skill => ScriptArg.Record(("level", ScriptArg.Of(skill.Level)), ("tier", ScriptArg.Of(skill.Tier))))),
        ], Always));
        domain.CharacterView(new CharacterView("progression", "CharacterProgression", "Classes, level and experience.",
        [
            Field(new("class_id", ExprType.Text, "Qualified ID of its first class, or null without classes.", Nullable: true), (_, character) => TextOrNull(character.Class?.QualifiedId)),
            Field(new("class_text", ExprType.Text, "Its classes and levels as people write them, such as \"Fighter 3 / Thief 2\"."), (_, character) => ScriptArg.Of(character.ClassText)),
            Field(ScriptField.RecordOf("classes", ClassLevel, "Its classes, in the order taken.", list: true), (_, character) =>
                ScriptArg.Records(character.ClassLevels().Select(entry => (IReadOnlyList<(string, ScriptArg)>)
                [
                    ("id", ScriptArg.Of(entry.Key.QualifiedId)),
                    ("local_id", ScriptArg.Of(entry.Key.Id)),
                    ("name", ScriptArg.Of(entry.Key.Name)),
                    ("level", ScriptArg.Of(entry.Value)),
                ]))),
            Field(new("level", ExprType.Number, "Total level."), (_, character) => ScriptArg.Of(character.Level)),
            Field(new("experience", ExprType.Number, "Experience points."), (_, character) => ScriptArg.Of(character.Experience)),
        ], (context, id) => Of(CampaignContext.Of(context), id).Levels.Count > 0));
        domain.CharacterView(new CharacterView("belongings", "CharacterBelongings", "What it wears and carries, and its money.",
        [
            Field(ScriptField.RecordOf("equipment", RpgScriptReads.ItemCopyInfo, "Worn item copies, in slot order.", list: true), (campaign, character) =>
                RpgScriptReads.ItemCopies(campaign, ItemPlaceResolver.EnumerateEquipment(campaign.Rules, character))),
            Field(ScriptField.RecordOf("pack", RpgScriptReads.ItemCopyInfo, "Item copies in its own pack. A pack the party shares is slice(\"pack\").", list: true), (campaign, character) =>
                RpgScriptReads.ItemCopies(campaign, ItemPlaceResolver.EnumeratePack(character.Pack, character.Id, character.Name))),
            Field(NumberMap("balances", "Money by currency ID."), (_, character) => Map(character.Balances, value => ScriptArg.Of(value))),
        ], Always));
        domain.CharacterView(new CharacterView("spells", "CharacterSpells", "Known, memorised and prepared spells, by qualified ID.",
        [
            Field(new("known", ExprType.Text, "Every spell it can use.", List: true), (campaign, character) => Ids(SpellAccess.EffectiveSpells(campaign.Rules, campaign.Campaign, character))),
            Field(new("memorised", ExprType.Text, "The copies it memorises each day.", List: true), (campaign, character) => Ids(CharacterRules.MemorisedPlan(campaign.Rules, character))),
            Field(new("memorised_chosen", ExprType.Boolean, "Whether that plan was chosen, rather than the default."), (_, character) => ScriptArg.Of(character.Memorised.Count > 0)),
            Field(new("prepared", ExprType.Text, "The prepared copies not yet cast.", List: true), (campaign, character) => Ids(CharacterRules.PreparedLeft(campaign.Rules, character))),
            Field(ScriptField.RecordOf("field", FieldSpell, "The spells it can cast outside combat.", list: true), (campaign, character) =>
                ScriptArg.Records(campaign.Runner.Spells.FieldSpellsOf(character).Select(offer => (IReadOnlyList<(string, ScriptArg)>)
                [
                    ("id", ScriptArg.Of(offer.Spell.QualifiedId)),
                    ("name", ScriptArg.Of(offer.Spell.Name)),
                    ("target", ScriptArg.Of(offer.Target)),
                    ("can_cast", ScriptArg.Of(offer.CanCast)),
                    ("reason", TextOrNull(offer.Reason)),
                    ("power_min", ScriptArg.Of(offer.PowerMin)),
                    ("power_max", ScriptArg.Of(offer.PowerMax)),
                    ("power_default", ScriptArg.Of(offer.PowerDefault)),
                ]))),
        ], Always));
        domain.BehaviorOwner(new BehaviorOwner(
            ScriptBehavior.CharacterOwner,
            "A character, by its permanent ID; create_character attaches them. self.owner is { kind, key, character, name }.",
            OwnerView));
        domain.ScriptOperation(new ScriptOperation(CreateCharacter, Create));
        PartyScripts.Register(domain);
        domain.Fact("character_created", "A script created a character: its ID, name and definition.");
    }

    public string DefinitionType => DefinitionTypes.Character.Name;

    public IReadOnlyList<CharacterField> Fields { get; } =
    [
        Field(new("name", ExprType.Text, "Its name now. Names can change or repeat, so keep the ID instead."), (_, character) => ScriptArg.Of(character.Name)),
        Field(new("definition", ExprType.Text, "Qualified ID of the definition it was made from, or null for one a player made.", Nullable: true), (_, character) => TextOrNull(character.Template?.QualifiedId)),
        Field(new("stable_id", ExprType.Text, "Stable entry ID linking this character to the cross-module character stable, or null.", Nullable: true), (_, character) => TextOrNull(character.StableId)),
        Field(new("portrait", ExprType.Text, "Qualified ID of its portrait asset, or null.", Nullable: true), (_, character) => TextOrNull(character.Portrait?.QualifiedId)),
        Field(new("tags", ExprType.Text, "Its tags.", List: true), (_, character) => ScriptArg.List(character.Tags.Order(StringComparer.Ordinal))),
        Field(new("traits", ExprType.Text, "Its traits, such as traits[\"gender\"].", Map: true), (_, character) => Map(character.Traits, value => ScriptArg.Of(value))),
        Field(new("party", ExprType.Text, "ID of the party it is in, or null.", Nullable: true), (campaign, character) =>
            TextOrNull(character.Party?.Id)),
        Field(ScriptField.RecordOf("position", Position, "Where it is, on its own or with the party or tactics body it is in. Null when it is on no map.", nullable: true), PositionOf),
        Field(ScriptField.RecordOf("director", Director, "The group that directs it, itself or with the party it travels with, or null.", nullable: true), (campaign, character) =>
            campaign.Runner.Claims.Of(character) is (GroupState group, GroupClaim claim) ? DirectorRecord(group, claim) : ScriptArg.Null),
    ];

    public bool Exists(DomainContext context, string id) => All(context).Find(id) is not null;

    public IEnumerable<string> Ids(DomainContext context) => All(context).All.Select(character => character.Id);

    public string AreaNamed(DomainContext context, string area) =>
        CampaignContext.Of(context).Rules.Find(DefinitionTypes.Area, area, out string? problem)?.QualifiedId
            ?? throw new ScriptValueException($"characters({{ area: \"{area}\" }}): {problem}");

    public IEnumerable<string> IdsIn(DomainContext context, string area) => Whereabouts.IdsIn(CampaignContext.Of(context), area);

    public IReadOnlyList<CharacterField> PartyFields => PartyScripts.Fields;

    public PartyMembership? Party(DomainContext context, string? id)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignParty players = campaign.Campaign.Characters;
        CharacterParty? party = id is null ? players.PlayerParty : campaign.Runner.Parties.Find(id);
        return party is not null ? new PartyMembership(party.Id, [.. party.Members.Ids], campaign.Runner.Parties.ActingLeader(party)?.Id)
            : id is null ? new PartyMembership("", [.. players.Members.Ids], players.Members.FirstOrDefault()?.Id)
            : null;
    }

    public IEnumerable<string> PartyIds(DomainContext context) => All(context).Parties.Select(party => party.Id);

    public string KeyedPartyId(DomainContext context, string module, string key, string? definition)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CharacterSource source = PartyScripts.SourceOf(module, definition is null ? null : PartyScripts.DefinitionNamed(campaign, "party_id", definition), key);
        return (source.Problem ?? campaign.Campaign.Characters.Ids.Conflict(source)) is string problem
            ? throw new ScriptValueException($"party_id(\"{key}\"): {problem}")
            : source.Id;
    }

    public string KeyedId(DomainContext context, string module, string definition, string key)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CharacterSource source = new(DefinitionNamed(campaign, definition, "character_id").QualifiedId, KeyedBy: module, Key: key);
        return (source.Problem ?? campaign.Campaign.Characters.Ids.Conflict(source)) is string problem
            ? throw new ScriptValueException($"character_id(\"{definition}\", \"{key}\"): {problem}")
            : source.Id;
    }

    public bool HasCapability(DomainContext context, string id, string capability) =>
        Of(CampaignContext.Of(context), id).Capabilities.Has(capability);

    public ScriptArg CapabilityField(DomainContext context, string id, string capability, string field) =>
        Of(CampaignContext.Of(context), id).Capabilities.ViewField(capability, field) ?? ScriptArg.Null;

    private static CharacterCollection All(DomainContext context) => CampaignContext.Of(context).Campaign.Characters.AllCharacters;

    private static Character Of(CampaignContext campaign, string id) =>
        campaign.Campaign.Characters.AllCharacters.Find(id) ?? throw new ScriptValueException($"no character has the ID '{id}'");

    private static bool Always(DomainContext context, string id) => true;

    private static CharacterField Field(ScriptField shape, Func<CampaignContext, Character, ScriptArg> read) => new(shape, (context, id) =>
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return read(campaign, Of(campaign, id));
    });

    private static ScriptField MapOf(string name, ScriptRecord record, string description) => new(name, ExprType.Text, description, Record: record, Map: true);

    private static ScriptField NumberMap(string name, string description) => new(name, ExprType.Number, description, Map: true);

    private static ScriptArg Map<T>(IEnumerable<KeyValuePair<string, T>> entries, Func<T, ScriptArg> read) =>
        ScriptArg.Record(entries.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => (entry.Key, read(entry.Value))).ToArray());

    private static ScriptArg Reading(decimal current, decimal max) => ScriptArg.Record(("current", ScriptArg.Of(current)), ("max", ScriptArg.Of(max)));

    private static ScriptArg Ids(IEnumerable<Definition> definitions) => ScriptArg.List(definitions.Select(definition => definition.QualifiedId));

    private static ScriptArg TextOrNull(string? text) => text is null ? ScriptArg.Null : ScriptArg.Of(text);

    /// <summary>The character as a fighter in the current separate-screen fight, which knows who is defeated and what has been drained.</summary>
    private static Combatant? Fighter(CampaignContext campaign, Character character) =>
        campaign.Runner.Fights.ActiveCombatRunner?.CombatantById(character.Id);

    private static ConditionSet ActiveConditionsOf(CampaignContext campaign, Character character) =>
        Fighter(campaign, character)?.ActiveConditions ?? character.ActiveConditions;

    private static Dictionary<string, decimal> EffectiveConditionValues(ActiveCondition entry)
    {
        Dictionary<string, decimal> values = new(StringComparer.Ordinal);
        if (entry.Condition.Json.TryGetProperty("values", out JsonElement defaults) && defaults.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in defaults.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number)
                {
                    values[prop.Name] = prop.Value.GetDecimal();
                }
            }
        }

        foreach ((string key, decimal val) in entry.Values)
        {
            values[key] = val;
        }

        return values;
    }

    private static ScriptArg Derived(CampaignContext campaign, Character character)
    {
        Evaluator evaluator = new(campaign.Rules, null);
        Creature creature = Fighter(campaign, character)?.Creature ?? character.ToCreature();
        List<(string, ScriptArg)> values = [];
        foreach (Definition derived in campaign.Rules.OfType(DefinitionTypes.Derived).OrderBy(definition => definition.Id, StringComparer.Ordinal))
        {
            try
            {
                values.Add((derived.Id, evaluator.Stat(creature, derived.Id)));
            }
            catch (ExpressionException)
            {
                // It needs a fight or dice, which a read has neither of.
            }
        }

        return ScriptArg.Record([.. values]);
    }

    private static ScriptArg PositionOf(CampaignContext campaign, Character character) =>
        PositionRecord(Whereabouts.Of(campaign, character));

    internal static ScriptArg PositionRecord(Whereabouts? where) =>
        where is Whereabouts at
            ? ScriptArg.Record(
                ("area", ScriptArg.Of(at.Area)),
                ("x", ScriptArg.Of(at.CellX)),
                ("y", ScriptArg.Of(at.CellY)),
                ("facing", at.Facing is Facing facing ? ScriptArg.Of(Facings.Name(facing)) : ScriptArg.Null))
            : ScriptArg.Null;

    private static Definition DefinitionNamed(CampaignContext campaign, string id, string call) =>
        campaign.Rules.Find(DefinitionTypes.Character, id, out string? problem) ?? throw new ScriptValueException($"{call}: {problem}");

    private static BehaviorOwnerView? OwnerView(DomainContext context, string id)
    {
        if (context is not CampaignContext campaign || campaign.Campaign.Characters.AllCharacters.Find(id) is not Character character)
        {
            return null;
        }

        string key = BehaviorOwner.KeyOf(ScriptBehavior.CharacterOwner, id);
        JsonObject info = new() { ["kind"] = ScriptBehavior.CharacterOwner, ["key"] = key, ["character"] = id, ["name"] = character.Name };
        return new BehaviorOwnerView(context.State.Get(ScriptsSection.Instance).AttachedTo(key), JsonSerializer.SerializeToElement(info));
    }

    private static void Create(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string module = context.OperatingModule ?? throw new ScriptValueException("create_character runs only as a script's op");
        Definition? definition = json.OptionalText("definition") is string defId
            ? DefinitionNamed(campaign, defId, "create_character")
            : null;
        string? explicitKey = json.OptionalText("key");
        ModuleScriptsLoaded? scripts = campaign.Rules.Scripts?.FindModule(module);

        // Everything is checked before anyone exists, so nobody is created without their data.
        List<string> problems = [];
        List<(string Name, JsonElement Value)> data = [];
        if (json.TryGetProperty("data", out JsonElement given))
        {
            foreach (JsonProperty entry in given.EnumerateObject())
            {
                string at = $"data.{entry.Name}";
                ScriptStateField? declared = scripts?.Declared.CharacterDataOrEmpty.FirstOrDefault(candidate => candidate.Name == entry.Name);
                if (declared is null)
                {
                    problems.Add($"{at}: {module} declares no character data '{entry.Name}' in scripts.character_data.");
                }
                else if (ScriptSchema.NormalizeJson(entry.Value, declared.Type, at, (path, message) => problems.Add($"{path}: {message}")) is JsonElement value)
                {
                    data.Add((entry.Name, value));
                }
            }
        }

        List<BehaviorAttachment> behaviors = json.TryGetProperty("behaviors", out JsonElement list)
            ? BehaviorAttachments.Read(
                list,
                "behaviors",
                ScriptBehavior.CharacterOwner,
                id => campaign.Rules.Scripts?.FindBehavior(id),
                BoardObjects.VisibleTo(campaign.Rules, module),
                (path, message) => problems.Add($"{path}: {message}"))
            : [];
        bool joinParty = json.OptionalBoolean("join_party") == true;
        bool waitInRoster = json.OptionalBoolean("wait_in_roster") == true;
        if (joinParty && waitInRoster)
        {
            problems.Add("join_party and wait_in_roster cannot both be true.");
        }

        string? overrideName = json.OptionalText("name");
        if (json.TryGetProperty("name", out _) && string.IsNullOrWhiteSpace(overrideName))
        {
            problems.Add("name: must not be blank.");
        }
        else if (definition is null && string.IsNullOrWhiteSpace(overrideName))
        {
            problems.Add("name: required when definition is omitted.");
        }

        Definition? overrideRace = null;
        if (json.OptionalText("race") is string raceId)
        {
            overrideRace = campaign.Rules.Find(DefinitionTypes.Race, raceId, out string? raceErr);
            if (overrideRace is null)
            {
                problems.Add($"race: {raceErr}");
            }
        }

        List<Definition> overrideClasses = [];
        if (json.OptionalText("class") is string classId)
        {
            Definition? cls = campaign.Rules.Find(DefinitionTypes.Class, classId, out string? classErr);
            if (cls is null)
            {
                problems.Add($"class: {classErr}");
            }
            else
            {
                overrideClasses.Add(cls);
            }
        }

        if (json.TryGetProperty("classes", out JsonElement classesEl) && classesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement clsItem in classesEl.EnumerateArray())
            {
                if (clsItem.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(clsItem.GetString()))
                {
                    Definition? cls = campaign.Rules.Find(DefinitionTypes.Class, clsItem.GetString()!, out string? clsErr);
                    if (cls is null)
                    {
                        problems.Add($"classes: {clsErr}");
                    }
                    else
                    {
                        overrideClasses.Add(cls);
                    }
                }
            }
        }

        List<string> overrideFeatures = [];
        if (json.TryGetProperty("features", out JsonElement featuresEl) && featuresEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement featItem in featuresEl.EnumerateArray())
            {
                if (featItem.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(featItem.GetString()))
                {
                    overrideFeatures.Add(featItem.GetString()!.Trim());
                }
            }
        }

        Definition? overridePortrait = null;
        if (json.OptionalText("portrait") is string portraitId)
        {
            List<ModuleDiagnostic> portraitProblems = [];
            overridePortrait = CharacterRules.FindPortrait(campaign.Rules, portraitId, portraitProblems);
            if (overridePortrait is null)
            {
                problems.Add($"portrait: {string.Join(" ", portraitProblems.Select(p => p.Message))}");
            }
        }

        int? overrideAge = null;
        if (json.OptionalInt32("age") is int ageVal)
        {
            if (ageVal < 0)
            {
                problems.Add("age: must be nonnegative.");
            }
            else
            {
                overrideAge = ageVal;
            }
        }

        List<(string Stat, decimal Value)> overrideAttributes = [];
        if (json.TryGetProperty("attributes", out JsonElement attrsEl) && attrsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in attrsEl.EnumerateObject())
            {
                if (!campaign.Rules.Stats.TryGetValue(entry.Name, out Stat? stat) || !stat.IsAttribute)
                {
                    problems.Add($"attributes.{entry.Name}: '{entry.Name}' is not an attribute in this module set.");
                }
                else if (entry.Value.ValueKind != JsonValueKind.Number)
                {
                    problems.Add($"attributes.{entry.Name}: expected a number.");
                }
                else
                {
                    overrideAttributes.Add((entry.Name, entry.Value.GetDecimal()));
                }
            }
        }

        List<(string Stat, decimal Value)> overrideStatBonuses = [];
        if (json.TryGetProperty("stat_bonuses", out JsonElement bonusesEl) && bonusesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in bonusesEl.EnumerateObject())
            {
                if (!campaign.Rules.Stats.TryGetValue(entry.Name, out Stat? stat) || stat.IsAttribute || stat.Type != ExprType.Number)
                {
                    problems.Add($"stat_bonuses.{entry.Name}: '{entry.Name}' is not a numeric derived stat in this module set.");
                }
                else if (entry.Value.ValueKind != JsonValueKind.Number)
                {
                    problems.Add($"stat_bonuses.{entry.Name}: expected a number.");
                }
                else
                {
                    overrideStatBonuses.Add((entry.Name, entry.Value.GetDecimal()));
                }
            }
        }

        List<(string Key, string Value)> overrideTraits = [];
        if (json.TryGetProperty("traits", out JsonElement traitsEl) && traitsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in traitsEl.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.Value.GetString()))
                {
                    overrideTraits.Add((entry.Name.Trim(), entry.Value.GetString()!.Trim()));
                }
            }
        }

        List<string> overrideTags = [];
        if (json.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement tag in tagsEl.EnumerateArray())
            {
                if (tag.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tag.GetString()))
                {
                    overrideTags.Add(tag.GetString()!.Trim());
                }
            }
        }

        if (problems.Count > 0)
        {
            throw new ScriptValueException($"create_character: {string.Join(" ", problems)}");
        }

        if (joinParty)
        {
            if (PartyDomain.PlaysAlone(campaign.Campaign.Campaign))
            {
                throw new ScriptRefusedException("create_character: this campaign uses a single player character, not a party.");
            }

            (_, int maxParty) = PartyDomain.SizeOf(campaign.Campaign.Campaign);
            if (campaign.Campaign.Party.Count >= maxParty)
            {
                throw new ScriptRefusedException($"create_character: {campaign.Campaign.Campaign.Name} allows at most {maxParty} party member(s).");
            }
        }

        CharacterPosition? position = null;
        bool placed = json.TryGetProperty("position", out JsonElement place);
        if (placed)
        {
            position = place.ValueKind == JsonValueKind.Null ? null
                : Placing.Resolve(campaign, place, area => Placing.AreaNamed(campaign, "create_character", area), out string? nowhere) ?? throw new ScriptRefusedException($"create_character: {nowhere}");
        }

        Character character;
        if (definition is not null)
        {
            character = campaign.Rules.Prototypes[definition].Copy();
            if (overrideName is not null)
            {
                character.Name = overrideName.Trim();
            }

            if (overrideRace is not null)
            {
                character.Race = overrideRace;
            }

            if (overridePortrait is not null)
            {
                character.Portrait = overridePortrait;
            }

            if (overrideAge is int explicitAge)
            {
                character.Age = explicitAge;
            }

            foreach ((string statName, decimal score) in overrideAttributes)
            {
                character.Attributes[statName] = score;
            }

            foreach ((string statName, decimal bonus) in overrideStatBonuses)
            {
                if (bonus == 0)
                {
                    character.StatBonuses.Remove(statName);
                }
                else
                {
                    character.StatBonuses[statName] = bonus;
                }
            }

            foreach ((string traitKey, string traitValue) in overrideTraits)
            {
                character.Traits[traitKey] = traitValue;
            }

            foreach (string tag in overrideTags)
            {
                character.Tags.Add(tag);
            }

            if (explicitKey is not null)
            {
                CharacterSource source = new(definition.QualifiedId, KeyedBy: module, Key: explicitKey);
                if (!campaign.Campaign.Characters.AllCharacters.AddNamed(character, source, out string problem))
                {
                    throw new ScriptRefusedException(problem);
                }
            }
            else if (!campaign.Campaign.Characters.AllCharacters.AddNew(character, out string addErr))
            {
                throw new ScriptRefusedException(addErr);
            }

            if (overrideClasses.Count > 0)
            {
                Evaluator classEval = new(campaign.Rules, new DiceRoller(DeterministicRandom.Shared, campaign.Campaign.Seed, $"character.made:{character.Id}"));
                CharacterMaker.ApplyStartingLevels(campaign.Rules, character, overrideClasses, classEval);
            }

            CharacterMaker.Finish(campaign.Rules, character, campaign.Campaign);
        }
        else
        {
            Dictionary<string, decimal>? attrMap = overrideAttributes.Count > 0
                ? overrideAttributes.ToDictionary(pair => pair.Stat, pair => pair.Value, StringComparer.Ordinal)
                : null;
            Dictionary<string, string>? traitMap = overrideTraits.Count > 0
                ? overrideTraits.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                : null;
            CharacterBuildSpec spec = new(
                overrideName!.Trim(),
                Race: overrideRace?.QualifiedId,
                Classes: overrideClasses.Count > 0 ? overrideClasses.Select(c => c.QualifiedId).ToList() : null,
                Attributes: attrMap,
                Features: overrideFeatures.Count > 0 ? overrideFeatures : null,
                Traits: traitMap,
                Tags: overrideTags.Count > 0 ? overrideTags : null,
                Age: overrideAge);
            List<ModuleDiagnostic> buildProblems = [];
            DiceRoller buildDice = new(DeterministicRandom.Shared, campaign.Campaign.Seed, $"character.custom:{campaign.Campaign.Characters.AllCharacters.All.Count()}:{overrideName.Trim()}");
            Character? built = CharacterMaker.Build(campaign.Rules, Character.StampsOf(campaign.Rules), spec, buildDice, buildProblems);
            if (built is null || buildProblems.Count > 0)
            {
                throw new ScriptRefusedException($"create_character: {string.Join(" ", buildProblems.Select(p => p.Message))}");
            }

            character = built;
            if (overridePortrait is not null)
            {
                character.Portrait = overridePortrait;
            }

            foreach ((string statName, decimal bonus) in overrideStatBonuses)
            {
                if (bonus == 0)
                {
                    character.StatBonuses.Remove(statName);
                }
                else
                {
                    character.StatBonuses[statName] = bonus;
                }
            }

            if (explicitKey is not null)
            {
                CharacterSource source = new($"{module}:custom", KeyedBy: module, Key: explicitKey);
                if (!campaign.Campaign.Characters.AllCharacters.AddNamed(character, source, out string problem))
                {
                    throw new ScriptRefusedException(problem);
                }
            }
            else if (!campaign.Campaign.Characters.AllCharacters.AddNew(character, out string addErr))
            {
                throw new ScriptRefusedException(addErr);
            }
        }

        if (joinParty)
        {
            campaign.Campaign.Party.Add(character);
            PackRules.Of(campaign.Campaign.Campaign, campaign.Campaign.Domains).Settle(campaign.Campaign);
            PartyFormation.Settle(campaign.Rules, campaign.Campaign);
        }
        else if (waitInRoster)
        {
            campaign.Campaign.Characters.Wait(character, Waiting.Tavern);
        }
        else if (placed)
        {
            Whereabouts.Set(campaign.Runner, character, position);
        }
        else if (definition is not null)
        {
            campaign.Runner.Actors.SendHome(character);
        }

        ScriptState state = context.State.Get(ScriptsSection.Instance);
        foreach ((string name, JsonElement value) in data)
        {
            state.Of(module).SetCharacterData(name, character.Id, value);
        }

        bool silent = (json.TryGetProperty("silent", out JsonElement silentEl) && silentEl.ValueKind == JsonValueKind.True)
            || !campaign.Runner.IsNoticeable(character);
        context.Emit(new CharacterCreatedFact(character.Id, character.Name, definition?.QualifiedId ?? "", Silent: silent));
        if (behaviors.Count > 0)
        {
            string key = BehaviorOwner.KeyOf(ScriptBehavior.CharacterOwner, character.Id);
            state.Attach(key, behaviors);
            campaign.Rules.Scripts?.StartBehaviors(context, key);
        }
    }
}

/// <summary>A module's own character data by name; each value is checked against its declaration when it is used.</summary>
internal sealed record CharacterDataKind : FieldKind
{
    public override string Describe() => "object of this module's character data by name";

    public override string? ShapeError(JsonElement value, string path) => Unless(value.ValueKind == JsonValueKind.Object, value, path);

    public override string? ScriptType(Func<string, bool> hasType) => "Partial<CharacterData>";
}
