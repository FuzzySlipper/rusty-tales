using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

/// <summary>Every definition type modules can declare. <c>tales schema</c> prints these.</summary>
public static partial class DefinitionTypes
{
    static DefinitionTypes()
    {
        // Built here, after every field initializer, because a generator's
        // emitted cells and doors take the same fields as an area's.
        EmittedCell = EmittedCellKind();
        EmittedDoor = EmittedDoorKind();
        Fragment = FragmentType();
        Generator = GeneratorType();
        IReadOnlyList<DefinitionType> targetTypes =
        [
            Attribute, Track, Currency, Derived, Table, Data, Race, Class, Advancement, Character, CombatBehavior,
            Feature, Reaction, Check, Condition, ItemState, Item, Slot, Economy, Spell, Action, Encounter, Combat, Party,
            CharacterCreation, Variable, Asset, ParahumanBundle, SoundBank, SoundCue, Fx, FxCue, Attachment, Prefab, Vignette, Tileset, TopicTable, Transport, Area, Event, Scene, Campaign, Figure, Skin, Lifepath,
            Generator, Fragment,
        ];
        Patch = new DefinitionType(
            "patch",
            "Replaces or removes top-level fields of an existing definition in a required module. Allowed in extension and campaign modules; patches apply in module load order and validation reports each one.",
            [
                new("target_type", new EnumKind(targetTypes.Select(type => type.Name).ToList()), true, "The definition type of the target, for example \"economy\", \"combat\" or \"character\"."),
                new("target", new TextKind(), true, "The target definition in a required module, written as \"module:id\"."),
                new("set", new PatchSetKind(), true, "Top-level fields of target_type to replace (or set to null to remove an optional field). Cannot set \"type\", \"id\" or \"extends\"."),
            ],
            """
            {
              "type": "patch",
              "id": "generous_shops",
              "target_type": "economy",
              "target": "classic:standard",
              "set": { "sell_fraction": 0.75 }
            }
            """);
        All = [.. targetTypes, Patch];
    }

    public static DefinitionType Data { get; } = new(
        "data",
        "Typed module-owned data table or structured value validated against an explicit schema and readable from scripts via def(\"data\", \"module:id\").",
        [
            new("name", new TextKind(), false, "Optional display name for this data definition."),
            new("schema", new ScriptSchemaKind(), true, "Schema declaring each row's type (when using \"rows\") or the value's type (when using \"value\")."),
            new("rows", new ListKind(new AnyJsonKind()), false, "Array of entries validated against \"schema\". Provide either \"rows\" or \"value\", not both."),
            new("value", new AnyJsonKind(), false, "Single structured value validated against \"schema\". Provide either \"rows\" or \"value\", not both."),
        ],
        """
        {
          "type": "data",
          "id": "camp_catalog",
          "name": "Camp Quartermaster Catalog",
          "schema": {
            "record": {
              "item": "string",
              "cost": "number",
              "stock": "number?"
            }
          },
          "rows": [
            { "item": "delver-rules:torch", "cost": 5, "stock": 10 },
            { "item": "delver-rules:ration", "cost": 12 }
          ]
        }
        """);

    public static DefinitionType Patch { get; }

    public static IReadOnlyList<DefinitionType> All { get; }

    public static DefinitionType? Find(string name) => All.FirstOrDefault(type => type.Name == name);

    /// <summary>
    /// Shared field kinds referenced across the partial files. Keeping them in a
    /// nested type guarantees they initialize on first access regardless of the
    /// order partial files initialize in.
    /// </summary>
    internal static class Shared
    {
        public static readonly ExpressionKind SelfNumber = new(ExprType.Number, Roots.Self);
        public static readonly ExpressionKind CombatNumber = new(ExprType.Number, Roots.Self | Roots.Target | Roots.Combat);
        public static readonly ExpressionKind ItemCombatNumber = new(ExprType.Number, Roots.Self | Roots.Target | Roots.Combat | Roots.Item);
        public static readonly ExpressionKind PlainNumber = new(ExprType.Number, Roots.None);
        public static readonly ExpressionKind FightNumber = new(ExprType.Number, Roots.Self | Roots.Combat);
        public static readonly ExpressionKind ClassNumber = new(ExprType.Number, Roots.Self | Roots.Class);
        public static readonly ModifierKind Modifier = new();
        public static readonly ModifierKind ItemModifier = new(Roots.Self | Roots.Item);
        public static readonly ModifierKind ClassModifier = new(Roots.Self | Roots.Class);
        public static readonly UseKind Use = new();

        public static readonly Field Boosts = new("boosts", new ListKind(new ObjectKind(
            [
                new("from", new ListKind(new StatKind(true)), false, "The attributes this boost may raise; one is fixed, several are the player's choice, and without it any attribute."),
            ])), false, "Under character creation with method \"boosts\": each entry raises one attribute by the creation's boost, and one source never boosts the same attribute twice.");

        public static readonly Field GrantKind = new("kind", new TextKind(), false, "The kind of feature chosen, as features name it, for example \"feat\" or \"background\". Give kind or kinds.");
        public static readonly Field GrantKinds = new("kinds", new ListKind(new TextKind()), false, "Kinds any of which may be chosen, for example [\"feat\", \"combat feat\"] for a general slot that also takes combat feats.");
        public static readonly Field GrantCount = new("count", new IntegerKind(), false, "How many to choose; without it, 1.");

        public static readonly Field Tags = new("tags", new ListKind(new TextKind()), false, $"Declarative tags on this definition ({DefinitionIds.FormatDescription}), such as \"undead\", \"dragon\" or \"evil\". Expressions test them with self.tag.<tag>, target.tag.<tag> or item.tag.<tag>.");

        public static readonly ObjectKind SkillPoints = new(
        [
            new("profession", SelfNumber, true, "Points available for skills allowed by the chosen profession, evaluated after attributes and features are chosen."),
            new("personal", SelfNumber, true, "Points available for any listed skill, evaluated after attributes and features are chosen."),
            new("skills", new MapKind(new StatKind(false), SelfNumber), true, "Base chance for each skill that may receive points, evaluated after attributes and features are chosen."),
        ]);

        public static readonly ObjectKind Viewmodel = new(
        [
            new("sheet", new ReferenceKind("asset", "picture"), true, "First-person held weapon picture or sprite sheet asset anchored to the bottom of the 3D viewport."),
            new("muzzle_flash", new ReferenceKind("asset", "picture"), false, "Optional fullbright muzzle-flash picture or sprite sheet overlaid during the effect/fire phase."),
            new("clips", new MapKind(new TextKind(), new TextKind()), false, "Optional mapping from viewmodel states (idle, windup, commit, effect, recovery, fire, reload, raise) to animation names in the sheet's \"animations\" map."),
            new("scale", new NumberKind(), false, "Optional viewmodel height scale multiplier (default 1.0)."),
            new("bob_amplitude", new NumberKind(), false, "Optional continuous-movement walk bob intensity multiplier (default 1.0; 0 disables bob)."),
            new("offset_x", new NumberKind(), false, "Optional horizontal offset in percent of viewport width (default 0; positive shifts right)."),
            new("offset_y", new NumberKind(), false, "Optional vertical offset in percent of viewport height (default 0)."),
            new("sway_amplitude", new NumberKind(), false, "Optional camera look-inertia sway multiplier (default 1.0; 0 disables look sway)."),
            new("motion_profile", new EnumKind(["none", "slash_arc", "thrust", "overhead_slam", "bow_draw", "wand_recoil"]), false, "Optional procedural swing/recoil motion curve layered over the sprite across windup -> commit -> effect -> recovery (default \"none\")."),
        ]);
    }
}
