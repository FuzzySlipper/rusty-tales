using System.Text.Encodings.Web;
using System.Text.Json;
using RustyTales.Kernel.Expressions;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Characters;

/// <summary>
/// Reads and writes a character as JSON. The file names the modules it was
/// made under; each must be loaded at a compatible version (same major
/// version, or same minor below 1.0.0). Extra modules, such as a campaign
/// that requires the ruleset, are fine.
/// </summary>
public static class CharacterFile
{
    public const int CurrentFormat = 1;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly IReadOnlyList<Kernel.Definitions.Field> LifepathRollFields =
    [
        new("kind", new RustyTales.Kernel.Definitions.TextKind(), true, "Qualification, survival, commission, advancement or ageing."),
        new("roll", new RustyTales.Kernel.Definitions.NumberKind(), true, "Raw dice result."),
        new("modifier", new RustyTales.Kernel.Definitions.NumberKind(), true, "Stat and fixed modifiers included in the total."),
        new("total", new RustyTales.Kernel.Definitions.NumberKind(), true, "Final result."),
        new("target", new RustyTales.Kernel.Definitions.NumberKind(), true, "Target for a success check, or 0 for ageing."),
        new("success", new RustyTales.Kernel.Definitions.BooleanKind(), true, "Whether the check succeeded."),
    ];

    /// <summary>The saved field for when a timer of <see cref="Conditions.ActiveCondition"/> began to wait.</summary>
    private static Kernel.Definitions.Field HeldAt(string name, string timer) => new(
        name,
        new Kernel.Definitions.MapKind(new Kernel.Definitions.ReferenceKind("condition"), new Kernel.Definitions.IntegerKind()),
        false,
        $"When the timer for the {timer} of held conditions began to wait, on the clock it counts on, because a group directs the character and holds their timers.");

    public static IReadOnlyList<Kernel.Definitions.Field> DataFields { get; } =
    [
        new("name", new RustyTales.Kernel.Definitions.TextKind(), true, "Character name."),
        new("capabilities", new RustyTales.Kernel.Definitions.JsonObjectKind(), false, "Versioned, domain-owned capability state attached to this character."),
        new("race", new RustyTales.Kernel.Definitions.ReferenceKind("race"), false, "Race; omit for a character without one. A character made with creation needs one if the ruleset has races."),
        new("creation", new RustyTales.Kernel.Definitions.ReferenceKind("character-creation"), false, "The creation rules that granted its first level choices; omit in a ruleset without character-creation or for fixed avatars."),
        new("lifepath", new RustyTales.Kernel.Definitions.ReferenceKind("lifepath"), false, "The term-by-term career rules used during creation."),
        new("age", new RustyTales.Kernel.Definitions.IntegerKind(), false, "Age after the recorded career terms."),
        new("career_terms", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("career", new RustyTales.Kernel.Definitions.TextKind(), true, "Career ID within the lifepath."),
            new("number", new RustyTales.Kernel.Definitions.IntegerKind(), true, "Term number, starting at 1."),
            new("age_before", new RustyTales.Kernel.Definitions.IntegerKind(), true, "Age before this term."),
            new("age_after", new RustyTales.Kernel.Definitions.IntegerKind(), true, "Age after this term."),
            new("rank_before", new RustyTales.Kernel.Definitions.IntegerKind(), true, "Career rank before the term."),
            new("rank_after", new RustyTales.Kernel.Definitions.IntegerKind(), true, "Career rank after the term."),
            new("qualification", new RustyTales.Kernel.Definitions.ObjectKind(LifepathRollFields), false, "Qualification roll result."),
            new("survival", new RustyTales.Kernel.Definitions.ObjectKind(LifepathRollFields), false, "Survival roll result."),
            new("commission", new RustyTales.Kernel.Definitions.ObjectKind(LifepathRollFields), false, "Commission roll result."),
            new("advancement", new RustyTales.Kernel.Definitions.ObjectKind(LifepathRollFields), false, "Advancement roll result."),
            new("aging", new RustyTales.Kernel.Definitions.ObjectKind(LifepathRollFields), false, "Ageing roll result."),
            new("ended", new RustyTales.Kernel.Definitions.BooleanKind(), true, "Whether this term ended prior history."),
            new("benefits_lost", new RustyTales.Kernel.Definitions.BooleanKind(), true, "Whether this term contributes no benefits."),
            new("choices", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.TextKind()), true, "Table choices supplied while resolving the term."),
            new("results", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.TextKind()), true, "Human-readable gains and outcomes from the term."),
        ])), false, "Persisted term ledger; it explains the actual rolls and choices that produced the character."),
        new("levels", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("class", new RustyTales.Kernel.Definitions.ReferenceKind("class"), false, "Class taken. A character's levels all have a class, or all leave it out."),
            new("gain", new RustyTales.Kernel.Definitions.NumberKind(), true, "Recorded level track gain, before hp_bonus."),
            new("features", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ReferenceKind("feature")), false, "Choices granted at this level."),
            new("boosts", new RustyTales.Kernel.Definitions.ListKind(new Definitions.StatKind(true)), false, "Attributes boosted at this level."),
            new("attributes", new RustyTales.Kernel.Definitions.MapKind(new Definitions.StatKind(true), new RustyTales.Kernel.Definitions.NumberKind()), false, "Optional attribute snapshot when conditional grants were evaluated at this level."),
        ])), false, "Levels in order, as exported from a character; omit (or leave empty) for a character without levels. A character made with creation needs a class at each level if the ruleset has classes."),
        new("class_experience", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.ReferenceKind("class"), new RustyTales.Kernel.Definitions.NumberKind()), false, "Experience per class for split advancement."),
        new("left_classes", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ReferenceKind("class")), false, "Classes left by a class change."),
        new("experience", new RustyTales.Kernel.Definitions.NumberKind(), false, "Total experience (defaults to 0 when omitted)."),
        new("attributes", new RustyTales.Kernel.Definitions.MapKind(new Definitions.StatKind(true), new RustyTales.Kernel.Definitions.NumberKind()), true, "Final attribute scores, including racial adjustments and boosts."),
        new("stat_bonuses", new RustyTales.Kernel.Definitions.MapKind(new Definitions.StatKind(false), new RustyTales.Kernel.Definitions.NumberKind()), false, "Persistent bonuses from staged creation, milestones or improvement checks."),
        new("keyed_modifiers", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("source", new RustyTales.Kernel.Definitions.TextKind(), true, "The source tag that set it (clear_modifier removes by it)."),
            new("scope", new RustyTales.Kernel.Definitions.EnumKind(["stat", "check"]), true, "What it modifies."),
            new("target", new RustyTales.Kernel.Definitions.TextKind(), true, "The stat ID or the check's qualified ID."),
            new("value", new RustyTales.Kernel.Definitions.NumberKind(), true, "Added to the stat or to the check's modifiers."),
        ])), false, "Runtime stat and check modifiers a set_modifier operation put on the character, keyed by source tag."),
        new("skill_allocations", new RustyTales.Kernel.Definitions.MapKind(new Definitions.StatKind(false), new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("profession", new RustyTales.Kernel.Definitions.NumberKind(), true, "Profession points spent on the skill."),
            new("personal", new RustyTales.Kernel.Definitions.NumberKind(), true, "Personal points spent on the skill."),
        ])), false, "Profession and personal points already committed by staged creation."),
        new("skill_point_options", new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("profession", new RustyTales.Kernel.Definitions.NumberKind(), true, "The evaluated profession budget from the first creation stage."),
            new("personal", new RustyTales.Kernel.Definitions.NumberKind(), true, "The evaluated personal budget from the first creation stage."),
            new("skills", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ObjectKind(
            [
                new("id", new RustyTales.Kernel.Definitions.TextKind(), true, "Derived skill ID."),
                new("base", new RustyTales.Kernel.Definitions.NumberKind(), true, "The evaluated skill base from the first creation stage."),
                new("current", new RustyTales.Kernel.Definitions.NumberKind(), true, "The evaluated current skill value from the first creation stage."),
                new("profession", new RustyTales.Kernel.Definitions.BooleanKind(), true, "Whether the selected profession allows points on this skill."),
            ])), true, "The evaluated skill choices."),
        ]), false, "Evaluated staged skill budgets, bases and profession eligibility."),
        new("skill_points_committed", new RustyTales.Kernel.Definitions.BooleanKind(), false, "Whether the staged skill choices have been committed."),
        new("skill_marks", new RustyTales.Kernel.Definitions.MapKind(new Definitions.StatKind(false), new RustyTales.Kernel.Definitions.IntegerKind()), false, "Successful skill uses waiting for an improvement check."),
        new("skill_points", new RustyTales.Kernel.Definitions.IntegerKind(), false, "Spendable ranked-skill points available to raise learned skills."),
        new("ranked_skills", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("level", new RustyTales.Kernel.Definitions.IntegerKind(), true, "Current skill level (>= 1)."),
            new("tier", new RustyTales.Kernel.Definitions.IntegerKind(), true, "Current mastery tier rank (1 = Normal, 2 = Expert, 3 = Master, 4 = Grandmaster, ...)."),
        ])), false, "Learned ranked skills keyed by local skill ID."),
        new("promotions", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.TextKind()), false, "Ordered class promotion history (qualified class IDs)."),
        new("milestone_features", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ReferenceKind("feature")), false, "Features granted by milestones outside class levels."),
        new("tracks", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("current", new RustyTales.Kernel.Definitions.NumberKind(), true, "Current track value."),
            new("max", new RustyTales.Kernel.Definitions.NumberKind(), false, "Own maximum for the level track; other maxima come from data."),
        ])), true, "All track values by their shared stat IDs."),
        new("balances", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.NumberKind()), false, "Money carried, by declared currency ID (defaults to {} when omitted)."),
        new("equipment", new RustyTales.Kernel.Definitions.ListKind(new Definitions.ItemEntryKind()), false, "Equipped items (item IDs, or { item, state } objects for a copy whose state differs from its start; defaults to [] when omitted). With the ruleset's slots, each sits in the first slot that takes its kind and has room, in this order."),
        new("pack", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.OrNullKind(new Definitions.ItemEntryKind())), false, "What the character carries in their own pack, by grid cell from the first; null marks an empty cell. Entries are item IDs, or { item, state } objects for a copy whose state differs from its start. A campaign with a shared pack moves these into it."),
        new("spells", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ReferenceKind("spell")), false, "Known spells."),
        new("memorised", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ReferenceKind("spell")), false, "Memorised copies."),
        new("prepared", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ReferenceKind("spell")), false, "Unspent prepared copies; omit for the full plan."),
        new("conditions", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ReferenceKind("condition")), false, "Held conditions (defaults to [] when omitted)."),
        new("condition_expiry_days", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.ReferenceKind("condition"), new RustyTales.Kernel.Definitions.NumberKind()), false, "Absolute fictional campaign days when held durable conditions end; every key must also be in conditions."),
        new("condition_expiry_steps", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.ReferenceKind("condition"), new RustyTales.Kernel.Definitions.IntegerKind()), false, "Absolute exploration step count when held step-timed durable conditions end; every key must also be in conditions."),
        new("condition_values", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.ReferenceKind("condition"), new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.NumberKind())), false, "Explicit numeric values bound to held conditions; every key must also be in conditions."),
        new("condition_expiry_ms", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.ReferenceKind("condition"), new RustyTales.Kernel.Definitions.IntegerKind()), false, "Absolute campaign clock time, in whole milliseconds, when held clock-timed conditions end; every key must also be in conditions."),
        new("condition_expiry_game_ms", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.ReferenceKind("condition"), new RustyTales.Kernel.Definitions.IntegerKind()), false, "Absolute unified game time, in whole milliseconds, when held systemic game-clock conditions end; every key must also be in conditions."),
        new("condition_next_emit_ms", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.ReferenceKind("condition"), new RustyTales.Kernel.Definitions.IntegerKind()), false, "Absolute campaign clock time, in whole milliseconds, when held emitting conditions next emit; every key must also be in conditions."),
        new("condition_next_turn_ms", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.ReferenceKind("condition"), new RustyTales.Kernel.Definitions.IntegerKind()), false, "Game time, in whole milliseconds, when the turn effects of held conditions with outside_combat continue next run; every key must also be in conditions."),
        HeldAt("condition_expiry_held_at", "ending"),
        HeldAt("condition_emit_held_at", "next emission"),
        HeldAt("condition_turn_held_at", "next turn effects"),
        new("dead", new RustyTales.Kernel.Definitions.BooleanKind(), false, "Whether they are dead: down whatever their tracks say, and past healing, until a revive operation."),
        new("spoils_paid", new RustyTales.Kernel.Definitions.BooleanKind(), false, "Whether the xp and loot for beating them have been given since they last stood."),
        new("fall_raised", new RustyTales.Kernel.Definitions.EnumKind(["none", "down", "dead"]), false, "What character.down and character.died have been raised for since they last stood; omitted when that is \"dead\" for the dead and \"none\" for anyone else."),
        new("casts_left", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.ReferenceKind("spell"), new RustyTales.Kernel.Definitions.IntegerKind()), false, "Casts left in the current fight, by spell; omitted when none are counted."),
        new("portrait", new RustyTales.Kernel.Definitions.ReferenceKind("asset", "picture"), false, "Portrait art (a picture slot; use the portrait tag to mark chooser art)."),
        new("look", new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("sprite", new RustyTales.Kernel.Definitions.ReferenceKind("asset", "figure"), false, "The sheet the character's figure is drawn with instead of its class figure's, such as a body type (a figure slot)."),
            new("choices", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.TextKind()), false, "Wardrobe choices the figure wears by param, for example { \"head\": \"braided\" }, from that sheet's \"wardrobe\". Equipped items' figure wears take their place."),
            new("palette", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.TextKind()), false, "Colours the character paints its model figure's palette zones, \"#rrggbb\" by zone, for example { \"primary\": \"#5f6e44\" }, over the figure's own \"palette\"; attachments it holds take them too unless they \"keep_colors\". The set_palette operation changes them in play."),
        ]), false, "How the character's figure looks; see `tales schema figure` for item wears."),
        new("perception", new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("scope", new RustyTales.Kernel.Definitions.TextKind(), true, "The module-authored expedition scope."),
            new("mode", new RustyTales.Kernel.Definitions.TextKind(), true, "The module-authored result mode."),
        ]), false, "The member's persisted perception result for the current expedition."),
        new("retained_spells", new RustyTales.Kernel.Definitions.BooleanKind(), false, "Whether this character retains spells from a former class or ruleset-bypassed learn_spell."),
        new("uses_former_classes", new RustyTales.Kernel.Definitions.BooleanKind(), false, "Calling on dormant classes."),
        new("forfeits_experience", new RustyTales.Kernel.Definitions.BooleanKind(), false, "Experience forfeited this adventure."),
        new("combat_control", new RustyTales.Kernel.Definitions.EnumKind(["automatic", "manual"]), false, "Preferred controller for the next combat; omit to use the campaign or host default."),
        new("tags", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.TextKind()), false, "General-purpose string tags carried on this character (for example \"scout\", \"android\", \"keyholder\"), readable in expressions via self.tag.<tag> and TypeScript scripts via character(id).tags and persisted across saves."),
        new("traits", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.TextKind()), false, "First-class persisted character traits (for example { \"gender\": \"female\" }), readable in expressions via self.trait.<id> and exposed in character(id).traits, UI projections, and character files."),
        new("story_flags", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.ScalarKind()), false, "Optional imported campaign story flags (applied to matching campaign variables when starting a campaign with this character)."),
        new("id", new RustyTales.Kernel.Definitions.TextKind(), false, "Stable deterministic character identifier persisted across saves, party reorders, tavern swaps, and area transitions."),
        new("maps", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.NumberKind())), false, "Persistent character-scoped keyed numeric maps (signed numbers keyed by string or integer key)."),
        new("bitsets", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.IntegerKind())), false, "Persistent character-scoped integer-indexed bitsets (sorted non-negative set bit indices)."),
        new("keep", new RustyTales.Kernel.Definitions.BooleanKind(), false, "Whether they stay in the campaign, on no map, once they are dead and their body is gone. Without it, those written in a module, made by a script with a key or once in the player's party stay, and others (a spawned body's members, a party's counted ones) are removed."),
        new("faction", new RustyTales.Kernel.Definitions.TextKind(), false, "The faction they belong to wherever they are. Without it, they have the faction of the tactics body they are in, and a party member has the party's."),
        new("attitudes", new RustyTales.Kernel.Definitions.ListKind(new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("toward", new AttitudeTowardKind(), true, "Whom it is toward. The first of these that they have for someone wins."),
            new("attitude", new RustyTales.Kernel.Definitions.EnumKind(Characters.Attitudes.Names), true, "How they feel."),
            new("reason", new RustyTales.Kernel.Definitions.TextKind(), false, "Why, for scripts and people to read."),
            new("until_calm", new RustyTales.Kernel.Definitions.BooleanKind(), false, "Whether it goes once they have given up a chase and are home again."),
        ])), false, "Attitudes of their own, which come before what their party and faction say."),
        new("services", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.ObjectKind(
        [
            new("on", new RustyTales.Kernel.Definitions.BooleanKind(), false, "Whether they offer it."),
            new("stock", new RustyTales.Kernel.Definitions.TextKind(), false, "Where its goods are kept."),
            new("till", new RustyTales.Kernel.Definitions.TextKind(), false, "Where its money is kept."),
        ])), false, "What set_service has changed about the services of their definition, by service."),
        new("pools", new RustyTales.Kernel.Definitions.MapKind(new RustyTales.Kernel.Definitions.TextKind(), new RustyTales.Kernel.Definitions.ObjectKind([new("current", new RustyTales.Kernel.Definitions.NumberKind(), false, "Current pool value."), new("max", new RustyTales.Kernel.Definitions.NumberKind(), false, "Maximum pool value.")])), false, "Persistent character-scoped named resource pools (for example per-realm spell point pools)."),
    ];

    private static readonly string[] Fields = ["format", "modules", "definition", "acts_as", .. DataFields.Select(field => field.Name)];

    public static string ToJson(Character character)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream, WriterOptions))
        {
            Write(writer, character);
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    /// <summary>Writes the character as one JSON object, for a file of its own or inside a save.</summary>
    public static void Write(Utf8JsonWriter writer, Character character)
    {
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", CurrentFormat);
            if (!string.IsNullOrWhiteSpace(character.Id))
            {
                writer.WriteString("id", character.Id);
            }
            writer.WriteString("name", character.Name);
            if (character.Capabilities.All.Any())
            {
                writer.WriteStartObject("capabilities");
                foreach ((ICharacterCapability capability, object state) in character.Capabilities.All)
                {
                    writer.WriteStartObject(capability.Id);
                    writer.WriteNumber("version", capability.Version);
                    writer.WriteStartObject("state");
                    capability.Write(writer, state);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }
            if (character.Template is Definition template)
            {
                writer.WriteString("definition", template.QualifiedId);
            }

            if (character.ActsAs is ActingLevel acting)
            {
                writer.WriteStartObject("acts_as");
                if (acting.Class is Definition actingClass)
                {
                    writer.WriteString("class", actingClass.QualifiedId);
                }

                if (acting.Level is int actingLevel)
                {
                    writer.WriteNumber("level", actingLevel);
                }

                writer.WriteEndObject();
            }

            writer.WriteStartArray("modules");
            foreach (ModuleStamp module in character.Modules)
            {
                writer.WriteStartObject();
                writer.WriteString("id", module.Id);
                writer.WriteString("version", module.Version.ToString());
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            if (character.Race is Definition race)
            {
                writer.WriteString("race", race.QualifiedId);
            }

            if (character.Creation is Definition creation)
            {
                writer.WriteString("creation", creation.QualifiedId);
            }

            if (character.Tags.Count > 0)
            {
                WriteStrings(writer, "tags", character.Tags.Order(StringComparer.Ordinal));
            }

            if (character.Traits.Count > 0)
            {
                writer.WriteStartObject("traits");
                foreach ((string tk, string tv) in character.Traits)
                {
                    writer.WriteString(tk, tv);
                }

                writer.WriteEndObject();
            }

            if (character.StoryFlags.Count > 0)
            {
                writer.WriteStartObject("story_flags");
                foreach ((string fk, Value fv) in character.StoryFlags)
                {
                    switch (fv.Type)
                    {
                        case ExprType.Boolean:
                            writer.WriteBoolean(fk, fv.Boolean);
                            break;
                        case ExprType.Number:
                            writer.WriteNumber(fk, fv.Number);
                            break;
                        default:
                            writer.WriteString(fk, fv.Text);
                            break;
                    }
                }

                writer.WriteEndObject();
            }

            if (character.Maps.Count > 0)
            {
                writer.WriteStartObject("maps");
                foreach ((string mapName, SortedDictionary<string, decimal> map) in character.Maps.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    if (map.Count == 0)
                    {
                        continue;
                    }

                    writer.WriteStartObject(mapName);
                    foreach ((string k, decimal v) in map)
                    {
                        writer.WriteNumber(k, v);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            if (character.Keep is bool keep)
            {
                writer.WriteBoolean("keep", keep);
            }

            if (character.Faction is string faction)
            {
                writer.WriteString("faction", faction);
            }

            if (character.Services.Count > 0)
            {
                writer.WriteStartObject("services");
                foreach ((string service, Domains.ServiceChange change) in character.Services)
                {
                    writer.WriteStartObject(service);
                    if (change.On is bool on)
                    {
                        writer.WriteBoolean("on", on);
                    }

                    if (change.Stock is string stock)
                    {
                        writer.WriteString("stock", stock);
                    }

                    if (change.Till is string till)
                    {
                        writer.WriteString("till", till);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            if (character.Attitudes.Count > 0)
            {
                writer.WriteStartArray("attitudes");
                foreach ((string toward, PersonalAttitude own) in character.Attitudes)
                {
                    writer.WriteStartObject();
                    writer.WriteString("toward", toward);
                    writer.WriteString("attitude", Characters.Attitudes.Name(own.Attitude));
                    if (own.Reason is string reason)
                    {
                        writer.WriteString("reason", reason);
                    }

                    if (own.UntilCalm)
                    {
                        writer.WriteBoolean("until_calm", true);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (character.Bitsets.Count > 0)
            {
                writer.WriteStartObject("bitsets");
                foreach ((string bitsetName, SortedSet<int> bits) in character.Bitsets.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    if (bits.Count == 0)
                    {
                        continue;
                    }

                    writer.WriteStartArray(bitsetName);
                    foreach (int bit in bits)
                    {
                        writer.WriteNumberValue(bit);
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }
            if (character.Lifepath is Definition lifepath)
            {
                writer.WriteString("lifepath", lifepath.QualifiedId);
                writer.WriteNumber("age", character.Age);
                writer.WriteStartArray("career_terms");
                foreach (LifepathTerm term in character.CareerTerms)
                {
                    writer.WriteStartObject();
                    writer.WriteString("career", term.Career);
                    writer.WriteNumber("number", term.Number);
                    writer.WriteNumber("age_before", term.AgeBefore);
                    writer.WriteNumber("age_after", term.AgeAfter);
                    writer.WriteNumber("rank_before", term.RankBefore);
                    writer.WriteNumber("rank_after", term.RankAfter);
                    WriteLifepathRoll(writer, "qualification", term.Qualification);
                    WriteLifepathRoll(writer, "survival", term.Survival);
                    WriteLifepathRoll(writer, "commission", term.Commission);
                    WriteLifepathRoll(writer, "advancement", term.Advancement);
                    WriteLifepathRoll(writer, "aging", term.Aging);
                    writer.WriteBoolean("ended", term.Ended);
                    writer.WriteBoolean("benefits_lost", term.BenefitsLost);
                    WriteStrings(writer, "choices", term.Choices);
                    WriteStrings(writer, "results", term.Results);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }
            else if (character.Age > 0)
            {
                writer.WriteNumber("age", character.Age);
            }
            writer.WriteStartArray("levels");
            foreach (LevelTaken level in character.Levels)
            {
                writer.WriteStartObject();
                if (level.Class is Definition levelClass)
                {
                    writer.WriteString("class", levelClass.QualifiedId);
                }

                writer.WriteNumber("gain", level.Gain);
                if (level.Features.Count > 0)
                {
                    WriteReferences(writer, "features", level.Features);
                }

                if (level.Boosts.Count > 0)
                {
                    writer.WriteStartArray("boosts");
                    foreach (string boost in level.Boosts)
                    {
                        writer.WriteStringValue(boost);
                    }

                    writer.WriteEndArray();
                }

                if (level.Attributes is { Count: > 0 } levelAttrs)
                {
                    writer.WriteStartObject("attributes");
                    foreach ((string attrId, decimal attrVal) in levelAttrs.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                    {
                        writer.WriteNumber(attrId, attrVal);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteNumber("experience", character.Experience);
            if (character.ClassExperience.Count > 0)
            {
                writer.WriteStartObject("class_experience");
                foreach ((Definition characterClass, decimal points) in character.ClassExperience)
                {
                    writer.WriteNumber(characterClass.QualifiedId, points);
                }

                writer.WriteEndObject();
            }

            if (character.LeftClasses.Count > 0)
            {
                WriteReferences(writer, "left_classes", character.LeftClasses);
            }

            writer.WriteStartObject("attributes");
            foreach ((string id, decimal score) in character.Attributes)
            {
                writer.WriteNumber(id, score);
            }

            writer.WriteEndObject();
            if (character.StatBonuses.Count > 0)
            {
                writer.WriteStartObject("stat_bonuses");
                foreach ((string id, decimal bonus) in character.StatBonuses)
                {
                    writer.WriteNumber(id, bonus);
                }

                writer.WriteEndObject();
            }

            if (character.KeyedModifiers.Count > 0)
            {
                writer.WriteStartArray("keyed_modifiers");
                foreach (KeyedModifier keyed in character.KeyedModifiers)
                {
                    writer.WriteStartObject();
                    writer.WriteString("source", keyed.Source);
                    writer.WriteString("scope", keyed.Scope);
                    writer.WriteString("target", keyed.Target);
                    writer.WriteNumber("value", keyed.Value);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (character.SkillAllocations.Count > 0)
            {
                writer.WriteStartObject("skill_allocations");
                foreach ((string id, SkillAllocation allocation) in character.SkillAllocations)
                {
                    writer.WriteStartObject(id);
                    writer.WriteNumber("profession", allocation.Profession);
                    writer.WriteNumber("personal", allocation.Personal);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            if (character.SkillPointData is SkillPointOptions options)
            {
                writer.WriteStartObject("skill_point_options");
                writer.WriteNumber("profession", options.Profession);
                writer.WriteNumber("personal", options.Personal);
                writer.WriteStartArray("skills");
                foreach (SkillPointOption skill in options.Skills)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", skill.Skill);
                    writer.WriteNumber("base", skill.Base);
                    writer.WriteNumber("current", skill.Current);
                    writer.WriteBoolean("profession", skill.ProfessionAllowed);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
                if (character.SkillPointsCommitted)
                {
                    writer.WriteBoolean("skill_points_committed", true);
                }
            }

            if (character.SkillMarks.Count > 0)
            {
                writer.WriteStartObject("skill_marks");
                foreach ((string id, int marks) in character.SkillMarks)
                {
                    writer.WriteNumber(id, marks);
                }

                writer.WriteEndObject();
            }

            if (character.SkillPoints > 0)
            {
                writer.WriteNumber("skill_points", character.SkillPoints);
            }

            if (character.RankedSkills.Count > 0)
            {
                writer.WriteStartObject("ranked_skills");
                foreach ((string id, RankedSkill skill) in character.RankedSkills.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    writer.WriteStartObject(id);
                    writer.WriteNumber("level", skill.Level);
                    writer.WriteNumber("tier", skill.Tier);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            if (character.PromotionHistory.Count > 0)
            {
                writer.WriteStartArray("promotions");
                foreach (string promoted in character.PromotionHistory)
                {
                    writer.WriteStringValue(promoted);
                }

                writer.WriteEndArray();
            }

            if (character.MilestoneFeatures.Count > 0)
            {
                WriteReferences(writer, "milestone_features", character.MilestoneFeatures);
            }

            character.Durable.WriteTracks(writer);
            writer.WriteStartObject("balances");
            foreach ((string currency, decimal amount) in character.Balances.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteNumber(currency, amount);
            }

            writer.WriteEndObject();
            writer.WriteStartArray("equipment");
            foreach (ItemCopy copy in character.Equipment.Copies)
            {
                WriteItemCopy(writer, copy);
            }

            writer.WriteEndArray();
            if (character.Pack.Count > 0)
            {
                writer.WriteStartArray("pack");
                foreach (ItemCopy? copy in character.Pack.CopyCells)
                {
                    if (copy is null)
                    {
                        writer.WriteNullValue();
                    }
                    else
                    {
                        WriteItemCopy(writer, copy);
                    }
                }

                writer.WriteEndArray();
            }

            if (character.Spells.Count > 0)
            {
                WriteReferences(writer, "spells", character.Spells);
            }

            if (character.RetainedSpells)
            {
                writer.WriteBoolean("retained_spells", true);
            }

            if (character.UsesFormerClasses)
            {
                writer.WriteBoolean("uses_former_classes", true);
            }

            if (character.ForfeitsExperience)
            {
                writer.WriteBoolean("forfeits_experience", true);
            }

            if (character.Memorised.Count > 0)
            {
                WriteReferences(writer, "memorised", character.Memorised);
            }

            if (character.Prepared is List<Definition> prepared)
            {
                WriteReferences(writer, "prepared", prepared);
            }

            character.Durable.WriteConditions(writer);

            if (character.Portrait is Definition portrait)
            {
                writer.WriteString("portrait", portrait.QualifiedId);
            }

            if (character.Look is CharacterLook look)
            {
                writer.WriteStartObject("look");
                if (look.Sprite is Definition sprite)
                {
                    writer.WriteString("sprite", sprite.QualifiedId);
                }

                if (look.Choices.Count > 0)
                {
                    writer.WriteStartObject("choices");
                    foreach ((string param, string choice) in look.Choices.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    {
                        writer.WriteString(param, choice);
                    }

                    writer.WriteEndObject();
                }

                if (look.Colors.Count > 0)
                {
                    writer.WriteStartObject("palette");
                    foreach ((string zone, string color) in look.Colors.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    {
                        writer.WriteString(zone, color);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            if (character.CombatControlPreference is CombatControlMode preference)
            {
                writer.WriteString("combat_control", preference == CombatControlMode.Manual ? "manual" : "automatic");
            }

            if (character.Perception is PerceptionState perception)
            {
                writer.WriteStartObject("perception");
                writer.WriteString("scope", perception.Scope);
                writer.WriteString("mode", perception.Mode);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }
    }

    /// <summary>Reads a character file against a loaded module set. Problems name the file and JSON path.</summary>
    public static Character? Read(string path, ModuleSet set, List<ModuleDiagnostic> problems)
    {
        using JsonDocument? document = JsonFiles.Parse(path, null, problems);
        if (document is null)
        {
            return null;
        }

        return new Reader(set.Rules!, Character.StampsOf(set), Problem(path, problems), null, "$", ReadMode.Made).Read(document.RootElement);
    }

    /// <summary>Reads a character from JSON inside another file, such as a save; problems are located at <paramref name="at"/>.</summary>
    /// <param name="warnings">
    /// Where a definition the modules no longer have is reported when it can be
    /// left out (a spell, feature, condition or item copy), as a save reads its
    /// characters; without it that refuses the character.
    /// </param>
    /// <param name="asPlayed">
    /// Whether the character comes from play rather than from an author. Play can leave
    /// one that couldn't be made from scratch (a drained attribute under a feature's
    /// requirement, a promotion that forbids worn armour), so only its shape and
    /// references are checked, not whether its choices are legal.
    /// </param>
    public static Character? Read(JsonElement root, string file, string at, ModuleSet set, List<ModuleDiagnostic> problems, List<ModuleDiagnostic>? warnings = null, bool asPlayed = false)
    {
        Action<string, string>? gone = warnings is null
            ? null
            : (jsonPath, message) => warnings.Add(new ModuleDiagnostic("save.dropped", $"{message} The character goes on without it.", File: file, JsonPath: jsonPath));
        return new Reader(set.Rules!, Character.StampsOf(set), Problem(file, problems), gone, at, asPlayed ? ReadMode.Played : ReadMode.Made).Read(root);
    }

    /// <summary>
    /// Reads a character from JSON inside a save's state section, as play left it, against
    /// <paramref name="rules"/>: <paramref name="error"/> takes each problem
    /// and <paramref name="gone"/> each definition the modules no longer have,
    /// left out of the character; both get the path from <paramref name="at"/>.
    /// </summary>
    public static Character? Read(JsonElement root, string at, RuleSet rules, Action<string, string> error, Action<string, string> gone)
    {
        List<ModuleStamp> loaded = rules.Modules.Select(module => new ModuleStamp(module.Manifest.Id, module.Manifest.Version)).ToList();
        return new Reader(rules, loaded, error, gone, at, ReadMode.Played).Read(root);
    }

    /// <summary>
    /// Reads a character for <see cref="CharacterImport"/>: whatever doesn't fit
    /// <paramref name="rules"/> is left out and told to <paramref name="leftOut"/>
    /// with its path. Null only when the name or race can't be read.
    /// </summary>
    internal static Character? ReadForImport(JsonElement root, RuleSet rules, IReadOnlyList<ModuleStamp> loaded, Action<string, string> leftOut)
    {
        return new Reader(rules, loaded, leftOut, leftOut, "$", ReadMode.Import).Read(root);
    }

    /// <summary>Reads a character definition's fixed values (<see cref="CharacterDefinitions"/>).</summary>
    internal static Character? ReadDefined(JsonElement root, RuleSet rules, Action<string, string> error)
    {
        return new Reader(rules, Character.StampsOf(rules), error, null, "$", ReadMode.Defined).Read(root);
    }

    /// <summary>Whether the character could have been made and advanced under <paramref name="rules"/>, as a character file must be.</summary>
    internal static bool IsLegal(RuleSet rules, Character character)
    {
        return new Reader(rules, [], (_, _) => { }, null, "$", ReadMode.Made).FindsLegal(character);
    }

    private static Action<string, string> Problem(string file, List<ModuleDiagnostic> problems)
    {
        return (jsonPath, message) => problems.Add(new ModuleDiagnostic("character.file", message, File: file, JsonPath: jsonPath));
    }

    /// <summary>
    /// Writes one item copy: as a bare item ID string when its state matches
    /// the definition's defaults, or as a compact object otherwise.
    /// </summary>
    internal static void WriteItemCopy(Utf8JsonWriter writer, ItemCopy copy)
    {
        Dictionary<string, JsonElement>? changed = ItemStates.Changed(copy);
        bool hasContents = copy.Contents.Count > 0;
        bool hasOwner = copy.Owner is not null;
        bool hasConditions = copy.Conditions.Count > 0;
        bool hasSpells = copy.InscribedSpells is not null;
        bool hasName = copy.CustomName is not null;
        bool hasUnknownName = copy.CustomUnknownName is not null;
        bool hasCost = copy.CustomCost.HasValue;
        bool hasWeight = copy.CustomWeight.HasValue;
        bool hasProps = copy.Props.Count > 0;
        if (changed is null && !hasContents && !hasOwner && !hasConditions && !hasSpells
            && !hasName && !hasUnknownName && !hasCost && !hasWeight && !hasProps)
        {
            writer.WriteStringValue(copy.Item.QualifiedId);
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("item", copy.Item.QualifiedId);
        if (hasName)
        {
            writer.WriteString("name", copy.CustomName);
        }

        if (hasUnknownName)
        {
            writer.WriteString("unknown_name", copy.CustomUnknownName);
        }

        if (hasCost)
        {
            writer.WriteNumber("cost", copy.CustomCost!.Value);
        }

        if (hasWeight)
        {
            writer.WriteNumber("weight", copy.CustomWeight!.Value);
        }

        if (hasOwner)
        {
            writer.WriteString("owner", copy.Owner);
        }

        if (changed is not null)
        {
            writer.WriteStartObject("state");
            foreach ((string key, Value value) in copy.State)
            {
                if (changed.ContainsKey(key))
                {
                    ItemStates.WriteValue(writer, key, value);
                }
            }

            writer.WriteEndObject();
        }

        if (hasProps)
        {
            writer.WriteStartObject("props");
            foreach ((string key, Value value) in copy.Props)
            {
                ItemStates.WriteValue(writer, key, value);
            }

            writer.WriteEndObject();
        }

        if (hasContents)
        {
            writer.WriteStartArray("contents");
            foreach (ItemCopy? child in copy.Contents)
            {
                if (child is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    WriteItemCopy(writer, child);
                }
            }

            writer.WriteEndArray();
        }

        if (hasConditions)
        {
            copy.CopyConditionSet().WriteFields(writer, omitWhenEmpty: true);
        }

        if (hasSpells)
        {
            WriteStrings(writer, "spells", copy.InscribedSpells!);
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads an item entry: an item ID, or <c>{ "item": id, "state"?: { key: value }, "contents"?: [ ... ] }</c> for a copy not in its start state or holding nested items.</summary>
    /// <param name="gone">Where an item the modules no longer have is reported, when that drops the copy rather than refusing; <paramref name="error"/> when null.</param>
    internal static ItemCopy? ReadItemCopy(
        JsonElement entry,
        string at,
        RuleSet rules,
        Action<string, string> error,
        Action<string, string>? gone = null,
        int depth = 0)
    {
        if (entry.ValueKind == JsonValueKind.String)
        {
            Definition? found = rules.Find(DefinitionTypes.Item, entry.GetString()!, out string? problem);
            if (found is null)
            {
                (gone ?? error)(at, problem!);
                return null;
            }

            return ItemCopy.Default(found);
        }

        if (entry.ValueKind != JsonValueKind.Object)
        {
            error(at, "Expected an item ID or { \"item\", \"state\"?, \"contents\"? } object.");
            return null;
        }

        foreach (JsonProperty property in entry.EnumerateObject())
        {
            if (property.Name is not ("item" or "name" or "unknown_name" or "cost" or "weight" or "props" or "state" or "level" or "charges" or "count" or "identified" or "cursed" or "contents" or "owner" or "spells")
                && !Conditions.ConditionSet.JsonFields.Contains(property.Name))
            {
                error($"{at}.{property.Name}", $"'{property.Name}' is not an item entry field. Fields: item, name, unknown_name, cost, weight, props, level, charges, count, identified, cursed, state, contents, owner, spells, {string.Join(", ", Conditions.ConditionSet.JsonFields)}.");
            }
        }

        if (!entry.TryGetProperty("item", out JsonElement itemElement) || itemElement.ValueKind != JsonValueKind.String)
        {
            error(at, "Missing \"item\": an item ID.");
            return null;
        }

        Definition? item = rules.Find(DefinitionTypes.Item, itemElement.GetString()!, out string? itemProblem);
        if (item is null)
        {
            (gone ?? error)($"{at}.item", itemProblem!);
            return null;
        }

        string? customUnknownName = null;
        if (entry.TryGetProperty("unknown_name", out JsonElement unkEl))
        {
            if (unkEl.ValueKind == JsonValueKind.String)
            {
                customUnknownName = unkEl.GetString();
            }
            else if (unkEl.ValueKind != JsonValueKind.Null)
            {
                error($"{at}.unknown_name", "\"unknown_name\" must be a string.");
            }
        }

        ItemCopy copy = ItemStates.ReadEntry(item, entry, at, error, customUnknownName: customUnknownName);

        if (entry.TryGetProperty("name", out JsonElement nameEl))
        {
            if (nameEl.ValueKind == JsonValueKind.String)
            {
                copy = copy.WithName(nameEl.GetString());
            }
            else if (nameEl.ValueKind != JsonValueKind.Null)
            {
                error($"{at}.name", "\"name\" must be a string.");
            }
        }

        if (entry.TryGetProperty("cost", out JsonElement costEl))
        {
            if (costEl.ValueKind == JsonValueKind.Number && costEl.TryGetDecimal(out decimal parsedCost) && parsedCost >= 0m)
            {
                copy = copy.WithCost(parsedCost);
            }
            else if (costEl.ValueKind != JsonValueKind.Null)
            {
                error($"{at}.cost", "\"cost\" must be a nonnegative number.");
            }
        }

        if (entry.TryGetProperty("weight", out JsonElement weightEl))
        {
            if (weightEl.ValueKind == JsonValueKind.Number && weightEl.TryGetDecimal(out decimal parsedWeight) && parsedWeight >= 0m)
            {
                copy = copy.WithWeight(parsedWeight);
            }
            else if (weightEl.ValueKind != JsonValueKind.Null)
            {
                error($"{at}.weight", "\"weight\" must be a nonnegative number.");
            }
        }

        if (entry.TryGetProperty("props", out JsonElement propsEl) && propsEl.ValueKind != JsonValueKind.Null)
        {
            if (propsEl.ValueKind != JsonValueKind.Object)
            {
                error($"{at}.props", "\"props\" must be an object mapping property keys to numbers, booleans, or strings.");
            }
            else
            {
                Dictionary<string, Value> props = new(StringComparer.Ordinal);
                foreach (JsonProperty prop in propsEl.EnumerateObject())
                {
                    if (ItemStates.ReadScalar(prop.Value) is Value scalar)
                    {
                        props[prop.Name] = scalar;
                    }
                    else
                    {
                        error($"{at}.props.{prop.Name}", $"Property '{prop.Name}' must be a number, boolean, or string.");
                    }
                }

                if (props.Count > 0)
                {
                    copy = copy.WithProps(props);
                }
            }
        }

        if (entry.TryGetProperty("owner", out JsonElement ownerEl))
        {
            if (ownerEl.ValueKind == JsonValueKind.String)
            {
                copy = copy.WithOwner(ownerEl.GetString());
            }
            else if (ownerEl.ValueKind != JsonValueKind.Null)
            {
                error($"{at}.owner", "\"owner\" must be a string (for example \"party\", \"character:camp.hall.smith\", or \"faction:britain\").");
            }
        }

        if (entry.TryGetProperty("contents", out JsonElement contentsEl))
        {
            if (depth >= ItemCopy.MaxNestingDepth)
            {
                error($"{at}.contents", $"Container nesting exceeds maximum depth ({ItemCopy.MaxNestingDepth}).");
                return copy;
            }

            if (contentsEl.ValueKind != JsonValueKind.Array)
            {
                error($"{at}.contents", "\"contents\" must be an array of item entries or null.");
                return copy;
            }

            List<ItemCopy?> children = [];
            int index = 0;
            foreach (JsonElement childEl in contentsEl.EnumerateArray())
            {
                if (childEl.ValueKind == JsonValueKind.Null)
                {
                    children.Add(null);
                }
                else
                {
                    children.Add(ReadItemCopy(childEl, $"{at}.contents[{index}]", rules, error, gone, depth + 1));
                }

                index++;
            }

            copy = copy.WithContents(children);
        }

        if (entry.TryGetProperty("conditions", out _))
        {
            Conditions.ConditionSet condSet = new();
            condSet.ReadFields(entry, at, rules, error, gone ?? error);
            if (condSet.Count > 0)
            {
                copy = copy.WithConditions(condSet);
            }
        }

        if (entry.TryGetProperty("spells", out JsonElement spellsEl))
        {
            if (spellsEl.ValueKind != JsonValueKind.Array)
            {
                error($"{at}.spells", "\"spells\" must be an array of spell IDs.");
            }
            else
            {
                List<string> spellIds = [];
                int sIdx = 0;
                foreach (JsonElement sEl in spellsEl.EnumerateArray())
                {
                    if (sEl.ValueKind != JsonValueKind.String)
                    {
                        error($"{at}.spells[{sIdx}]", "Each inscribed spell entry must be a spell ID string.");
                    }
                    else if (rules.Find(DefinitionTypes.Spell, sEl.GetString()!, out string? spellProblem) is Definition resolvedSpell)
                    {
                        spellIds.Add(resolvedSpell.QualifiedId);
                    }
                    else
                    {
                        (gone ?? error)($"{at}.spells[{sIdx}]", spellProblem!);
                    }

                    sIdx++;
                }

                copy = copy.WithSpells(spellIds);
            }
        }

        return copy;
    }

    private static void WriteReferences(Utf8JsonWriter writer, string name, IEnumerable<Definition> definitions)
    {
        writer.WriteStartArray(name);
        foreach (Definition definition in definitions)
        {
            writer.WriteStringValue(definition.QualifiedId);
        }

        writer.WriteEndArray();
    }

    private static void WriteStrings(Utf8JsonWriter writer, string name, IEnumerable<string> values)
    {
        writer.WriteStartArray(name);
        foreach (string value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    private static void WriteLifepathRoll(Utf8JsonWriter writer, string name, LifepathRoll? roll)
    {
        if (roll is not LifepathRoll result)
        {
            return;
        }

        writer.WriteStartObject(name);
        writer.WriteString("kind", result.Kind);
        writer.WriteNumber("roll", result.Roll);
        writer.WriteNumber("modifier", result.Modifier);
        writer.WriteNumber("total", result.Total);
        writer.WriteNumber("target", result.Target);
        writer.WriteBoolean("success", result.Success);
        writer.WriteEndObject();
    }

    /// <summary>What a read asks of a character beyond its shape.</summary>
    private enum ReadMode
    {
        /// <summary>From an author: any problem refuses it, and its choices must be legal.</summary>
        Made,

        /// <summary>From a character definition: as <see cref="Made"/>, but what the definition leaves to dice may be missing.</summary>
        Defined,

        /// <summary>From play: any problem with its shape refuses it.</summary>
        Played,

        /// <summary>From another module set: each value with a problem is left out, and the rest is kept.</summary>
        Import,
    }

    private sealed class Reader(RuleSet rules, IReadOnlyList<ModuleStamp> loadedModules, Action<string, string> error, Action<string, string>? gone, string prefix, ReadMode mode)
    {
        private readonly RuleSet _rules = rules;
        private int _errors;

        public Character? Read(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                Error("$", "A character file must be a JSON object, as written by `tales character new`.");
                return null;
            }

            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (!Fields.Contains(property.Name))
                {
                    Error($"$.{property.Name}", $"'{property.Name}' is not a character field. Fields: {string.Join(", ", Fields)}.");
                }
            }

            if (Number(root, "format") is decimal format && format != CurrentFormat)
            {
                Error("$.format", $"Character format {format} is not supported; this tales reads format {CurrentFormat}.");
            }

            List<ModuleStamp> modules = ReadModules(root);
            string? name = Text(root, "name");
            Definition? creation = root.TryGetProperty("creation", out _) ? Reference(root, "creation", DefinitionTypes.CharacterCreation) : null;
            // Creation asks for a race and class when the ruleset has them; any other character may go without.
            Definition? race = root.TryGetProperty("race", out _) || (creation is not null && _rules.OfType(DefinitionTypes.Race).Any())
                ? Reference(root, "race", DefinitionTypes.Race)
                : null;
            Definition? lifepath = root.TryGetProperty("lifepath", out _) ? Reference(root, "lifepath", DefinitionTypes.Lifepath) : null;
            decimal? experience = root.TryGetProperty("experience", out _) ? Number(root, "experience") : 0m;
            Dictionary<string, decimal> balances = ReadBalances(root);
            if (_errors > 0 || name is null)
            {
                return null;
            }

            Character character = new() { Id = root.TryGetProperty("id", out _) ? (Text(root, "id") ?? "") : "", Name = name, Modules = modules, Race = race, Creation = creation, Lifepath = lifepath };
            if (root.TryGetProperty("definition", out _))
            {
                character.Template = ReadTemplate(root);
            }

            ReadActsAs(root, character);
            ReadCapabilities(root, character);
            if (root.TryGetProperty("maps", out JsonElement mapsEl))
            {
                if (mapsEl.ValueKind != JsonValueKind.Object)
                {
                    Error("$.maps", "\"maps\" must be an object mapping map names to key-number dictionaries.");
                }
                else
                {
                    foreach (JsonProperty mapProp in mapsEl.EnumerateObject())
                    {
                        if (mapProp.Value.ValueKind != JsonValueKind.Object)
                        {
                            Error($"$.maps.{mapProp.Name}", "Each keyed map must be an object of numeric values.");
                            continue;
                        }

                        SortedDictionary<string, decimal> map = new(StringComparer.Ordinal);
                        foreach (JsonProperty kv in mapProp.Value.EnumerateObject())
                        {
                            if (kv.Value.ValueKind != JsonValueKind.Number || !kv.Value.TryGetDecimal(out decimal num))
                            {
                                Error($"$.maps.{mapProp.Name}.{kv.Name}", "Keyed map values must be numbers.");
                                continue;
                            }

                            map[kv.Name] = num;
                        }

                        if (map.Count > 0)
                        {
                            character.Maps[mapProp.Name] = map;
                        }
                    }
                }
            }

            ReadAttitudes(root, character);
            ReadServices(root, character);
            if (root.TryGetProperty("bitsets", out JsonElement bitsetsEl))
            {
                if (bitsetsEl.ValueKind != JsonValueKind.Object)
                {
                    Error("$.bitsets", "\"bitsets\" must be an object mapping bitset names to arrays of non-negative bit indices.");
                }
                else
                {
                    foreach (JsonProperty bitProp in bitsetsEl.EnumerateObject())
                    {
                        if (bitProp.Value.ValueKind != JsonValueKind.Array)
                        {
                            Error($"$.bitsets.{bitProp.Name}", "Each bitset must be an array of non-negative integers.");
                            continue;
                        }

                        SortedSet<int> bits = [];
                        int bi = 0;
                        foreach (JsonElement bitEl in bitProp.Value.EnumerateArray())
                        {
                            if (bitEl.ValueKind != JsonValueKind.Number || !bitEl.TryGetInt32(out int bitIdx) || bitIdx < 0)
                            {
                                Error($"$.bitsets.{bitProp.Name}[{bi}]", "Bitset entries must be non-negative integers.");
                            }
                            else
                            {
                                bits.Add(bitIdx);
                            }

                            bi++;
                        }

                        if (bits.Count > 0)
                        {
                            character.Bitsets[bitProp.Name] = bits;
                        }
                    }
                }
            }
            if (root.TryGetProperty("keep", out JsonElement keep))
            {
                if (keep.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    Error("$.keep", "\"keep\" must be true or false.");
                }
                else
                {
                    character.Keep = keep.GetBoolean();
                }
            }

            if (root.TryGetProperty("tags", out JsonElement tagsEl))
            {
                if (tagsEl.ValueKind != JsonValueKind.Array)
                {
                    Error("$.tags", "\"tags\" must be an array of non-empty strings.");
                }
                else
                {
                    int ti = 0;
                    foreach (JsonElement tagItem in tagsEl.EnumerateArray())
                    {
                        if (tagItem.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(tagItem.GetString()))
                        {
                            Error($"$.tags[{ti}]", "Each character tag must be a non-empty string.");
                        }
                        else
                        {
                            character.Tags.Add(tagItem.GetString()!.Trim());
                        }

                        ti++;
                    }
                }
            }
            if (root.TryGetProperty("traits", out JsonElement traitsEl))
            {
                if (traitsEl.ValueKind != JsonValueKind.Object)
                {
                    Error("$.traits", "\"traits\" must be an object mapping trait IDs to string values.");
                }
                else
                {
                    foreach (JsonProperty traitProp in traitsEl.EnumerateObject())
                    {
                        if (traitProp.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(traitProp.Value.GetString()))
                        {
                            Error($"$.traits.{traitProp.Name}", "Each character trait value must be a non-empty string.");
                        }
                        else
                        {
                            character.Traits[traitProp.Name] = traitProp.Value.GetString()!.Trim();
                        }
                    }
                }
            }

            if (root.TryGetProperty("story_flags", out JsonElement storyFlagsEl))
            {
                if (storyFlagsEl.ValueKind != JsonValueKind.Object)
                {
                    Error("$.story_flags", "\"story_flags\" must be an object mapping variable names to boolean, number, or string values.");
                }
                else
                {
                    foreach (JsonProperty fp in storyFlagsEl.EnumerateObject())
                    {
                        switch (fp.Value.ValueKind)
                        {
                            case JsonValueKind.True:
                            case JsonValueKind.False:
                                character.StoryFlags[fp.Name] = Value.Of(fp.Value.GetBoolean());
                                break;
                            case JsonValueKind.Number when fp.Value.TryGetDecimal(out decimal num):
                                character.StoryFlags[fp.Name] = Value.Of(num);
                                break;
                            case JsonValueKind.String:
                                character.StoryFlags[fp.Name] = Value.Of(fp.Value.GetString() ?? "");
                                break;
                            default:
                                Error($"$.story_flags.{fp.Name}", "Each story_flags value must be a boolean, number, or string.");
                                break;
                        }
                    }
                }
            }
            character.CombatControlPreference = ReadCombatControl(root);
            if (!ReadLevels(root, character))
            {
                return null;
            }

            ReadLifepath(root, character);

            character.Experience = experience ?? 0;
            ReadList(root, "left_classes", DefinitionTypes.Class, character.LeftClasses);
            if (root.TryGetProperty("class_experience", out JsonElement classExperience))
            {
                ReadClassExperience(classExperience, character);
            }

            foreach ((string currency, decimal amount) in balances)
            {
                character.Balances[currency] = amount;
            }
            ReadAttributes(root, character);
            ReadStatBonuses(root, character);
            ReadKeyedModifiers(root, character);
            ReadSkillAllocations(root, character);
            ReadSkillPointOptions(root, character);
            ReadSkillMarks(root, character);
            ReadRankedSkills(root, character);
            ReadList(root, "milestone_features", DefinitionTypes.Feature, droppable: true, into: character.MilestoneFeatures);
            ReadTracks(root, character);
            if (character.Experience < 0)
            {
                Error("$.experience", "experience can't be negative.");
            }

            // Before equipment: a character calling on a former class may hold what that class allows.
            character.UsesFormerClasses = Flag(root, "uses_former_classes");
            character.ForfeitsExperience = Flag(root, "forfeits_experience");
            if (mode is ReadMode.Made or ReadMode.Defined && character.UsesFormerClasses && !character.HasDormantClasses())
            {
                Error("$.uses_former_classes", $"{character.Name} has no class waiting for its new class to pass it, so it can't call on one. Leave the field out.");
            }

            ReadEquipment(root, "equipment", character.Equipment);
            ReadPack(root, "pack", character.Pack);
            character.RetainedSpells = Flag(root, "retained_spells");
            ReadList(root, "spells", DefinitionTypes.Spell, droppable: true, into: character.Spells);
            ReadList(root, "memorised", DefinitionTypes.Spell, droppable: true, into: character.Memorised);
            if (root.TryGetProperty("prepared", out _))
            {
                List<Definition> prepared = [];
                ReadList(root, "prepared", DefinitionTypes.Spell, prepared, droppable: true);
                character.Prepared = prepared;
            }

            if (root.TryGetProperty("portrait", out JsonElement portrait) && Resolve(portrait, "$.portrait", DefinitionTypes.Asset) is Definition asset)
            {
                if (CharacterRules.PortraitProblem(asset) is string problem)
                {
                    Error("$.portrait", problem);
                }
                else
                {
                    character.Portrait = asset;
                }
            }

            ReadLook(root, character);
            ReadPerception(root, character);

            if (mode == ReadMode.Made || mode == ReadMode.Defined && WasAdvanced(character))
            {
                CheckLegal(character);
            }

            return _errors > 0 ? null : character;
        }

        /// <summary>
        /// Whether a definition's character has levels it took, and scores to check them with: without levels nothing
        /// limits its gear and spells, and a score left to dice isn't known until someone is made.
        /// </summary>
        private bool WasAdvanced(Character character) =>
            character.Template!.TryGet("progression", out _)
            && _rules.OfType(DefinitionTypes.Attribute).All(attribute => character.Attributes.ContainsKey(attribute.Id) || attribute.Json.TryGetProperty("default", out _));

        public bool FindsLegal(Character character)
        {
            CheckLegal(character);
            return _errors == 0;
        }

        private Definition? ReadTemplate(JsonElement root)
        {
            string id = Text(root, "definition") ?? "";
            return Resolve(id, "$.definition", DefinitionTypes.Character);
        }

        private void ReadActsAs(JsonElement root, Character character)
        {
            if (!root.TryGetProperty("acts_as", out JsonElement acts))
            {
                return;
            }

            if (acts.ValueKind != JsonValueKind.Object)
            {
                Error("$.acts_as", "acts_as must be an object { \"class\"?, \"level\"? }.");
                return;
            }

            Definition? actingClass = acts.TryGetProperty("class", out _) ? Reference(acts, "class", DefinitionTypes.Class, "$.acts_as") : null;
            int? level = acts.TryGetProperty("level", out JsonElement given) && given.ValueKind == JsonValueKind.Number && given.TryGetInt32(out int whole) ? whole : null;
            character.ActsAs = new ActingLevel(actingClass, level);
        }

        private void ReadCapabilities(JsonElement root, Character character)
        {
            if (!root.TryGetProperty("capabilities", out JsonElement capabilities))
            {
                return;
            }

            if (capabilities.ValueKind != JsonValueKind.Object)
            {
                Error("$.capabilities", "capabilities must map capability IDs to versioned states.");
                return;
            }

            foreach (JsonProperty entry in capabilities.EnumerateObject())
            {
                string path = $"$.capabilities.{entry.Name}";
                ICharacterCapability? capability = _rules.Domains.CharacterCapabilities.FirstOrDefault(candidate => candidate.Id == entry.Name);
                if (capability is null)
                {
                    Error(path, $"No registered domain owns character capability '{entry.Name}'; its state cannot be read.");
                    continue;
                }

                if (entry.Value.ValueKind != JsonValueKind.Object
                    || !entry.Value.TryGetProperty("version", out JsonElement version)
                    || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int saved)
                    || !entry.Value.TryGetProperty("state", out JsonElement state) || state.ValueKind != JsonValueKind.Object)
                {
                    Error(path, $"Expected {{ \"version\": {capability.Version}, \"state\": {{ ... }} }} for '{entry.Name}'.");
                    continue;
                }

                if (saved != capability.Version)
                {
                    Error($"{path}.version", $"'{entry.Name}' state is version {saved}; this domain reads version {capability.Version}.");
                    continue;
                }

                string statePath = $"{path}.state";
                capability.ReadInto(state, _rules,
                    (at, message) => Error(statePath + at[1..], message),
                    (at, message) => Gone(statePath + at[1..], message),
                    character.Capabilities);
            }
        }

        /// <summary>Checks that the character could have been made and advanced this way: its gear, spells, staged skills and level choices.</summary>
        private void CheckLegal(Character character)
        {
            for (int index = 0; index < character.Equipment.Count; index++)
            {
                ItemCopy copy = character.Equipment.CopyAt(index);
                if (!copy.Cursed && CharacterRules.EquipmentProblem(_rules, character, copy, checkEquipWhen: false) is string refused)
                {
                    Error($"$.equipment[{index}]", refused);
                }
            }

            bool allowRetainedSpells = CharacterMutations.AllowsRetainedSpells(_rules) || character.RetainedSpells;
            for (int index = 0; index < character.Spells.Count; index++)
            {
                Definition spell = character.Spells[index];
                if (CharacterRules.IsInertSpell(spell) || allowRetainedSpells)
                {
                    continue;
                }

                if (CharacterRules.SpellProblem(_rules, character, spell) is string unknown)
                {
                    Error($"$.spells[{index}]", unknown);
                }
            }

            Dictionary<Definition, decimal> budgets = CharacterRules.Budgets(_rules, character);
            for (int index = 0; index < character.Memorised.Count; index++)
            {
                if (CharacterRules.MemorisedProblem(_rules, character, character.Memorised[index], budgets) is string unmemorised)
                {
                    Error($"$.memorised[{index}]", unmemorised);
                }
            }

            // Copies prepared before the list changed in play stay until the next rest, so they need only be known spells it prepares.
            for (int index = 0; index < (character.Prepared?.Count ?? 0); index++)
            {
                Definition prepared = character.Prepared![index];
                if (!character.Spells.Contains(prepared) || !CharacterRules.NeedsPreparing(_rules, character, prepared))
                {
                    Error($"$.prepared[{index}]", $"{prepared.Name} isn't a spell {character.Name} knows and prepares. \"prepared\" lists the memorised copies not yet cast.");
                }
            }

            List<ModuleDiagnostic> stagedProblems = [];
            CharacterRules.ValidateSkillPointState(_rules, character, stagedProblems);
            foreach (ModuleDiagnostic problem in stagedProblems)
            {
                Error(problem.JsonPath ?? "$.skill_point_options", problem.Message);
            }

            if (_errors == 0)
            {
                List<ModuleDiagnostic> history = [];
                CharacterRules.CheckHistory(_rules, character, history);
                foreach (ModuleDiagnostic problem in history)
                {
                    Error("$.levels", problem.Message);
                }
            }
        }

        private void ReadPerception(JsonElement root, Character character)
        {
            if (!root.TryGetProperty("perception", out JsonElement perception))
            {
                return;
            }

            if (perception.ValueKind != JsonValueKind.Object)
            {
                Error("$.perception", "perception must be an object with nonempty scope and mode text.");
                return;
            }

            foreach (JsonProperty property in perception.EnumerateObject())
            {
                if (property.Name is not ("scope" or "mode"))
                {
                    Error($"$.perception.{property.Name}", $"'{property.Name}' is not a perception field. Fields: scope, mode.");
                }
            }

            string? scope = perception.TryGetProperty("scope", out JsonElement scopeValue) && scopeValue.ValueKind == JsonValueKind.String
                ? scopeValue.GetString()
                : null;
            string? mode = perception.TryGetProperty("mode", out JsonElement modeValue) && modeValue.ValueKind == JsonValueKind.String
                ? modeValue.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(scope))
            {
                Error("$.perception.scope", "perception.scope must be nonempty text.");
            }

            if (string.IsNullOrWhiteSpace(mode))
            {
                Error("$.perception.mode", "perception.mode must be nonempty text.");
            }

            if (scope is not null && mode is not null && !string.IsNullOrWhiteSpace(scope) && !string.IsNullOrWhiteSpace(mode))
            {
                character.Perception = new PerceptionState(scope, mode);
            }
        }

        /// <summary>Reads "levels": one { "class", "gain", "features"? } per character level, none past its class's last level. A character not made with creation may have none, or leave out every class.</summary>
        private bool ReadLevels(JsonElement root, Character character)
        {
            bool needsClass = character.Creation is not null && _rules.OfType(DefinitionTypes.Class).Any();
            if (!root.TryGetProperty("levels", out JsonElement levels))
            {
                if (!needsClass)
                {
                    return true;
                }

                Error("$.levels", "\"levels\" must be an array with one { \"class\", \"gain\", \"features\"?, \"boosts\"? } per character level, first to last, and at least one.");
                return false;
            }

            if (levels.ValueKind != JsonValueKind.Array || (levels.GetArrayLength() == 0 && needsClass))
            {
                Error("$.levels", "\"levels\" must be an array with one { \"class\", \"gain\", \"features\"?, \"boosts\"? } per character level, first to last, and at least one.");
                return false;
            }

            int before = _errors;
            int index = 0;
            bool classless = !needsClass && levels.EnumerateArray().All(level => level.ValueKind == JsonValueKind.Object && !level.TryGetProperty("class", out _));
            foreach (JsonElement level in levels.EnumerateArray())
            {
                string at = $"$.levels[{index}]";
                index++;
                if (level.ValueKind != JsonValueKind.Object)
                {
                    Error(at, "Each level must be an object { \"class\", \"gain\", \"features\"? }.");
                    continue;
                }

                if (!classless && !needsClass && !level.TryGetProperty("class", out _))
                {
                    Error($"{at}.class", "This level has no \"class\" and another has one: a character's levels all have a class or all leave it out.");
                    continue;
                }

                Definition? characterClass = classless ? null : Reference(level, "class", DefinitionTypes.Class, at);
                List<Definition> features = [];
                ReadList(level, "features", DefinitionTypes.Feature, features, at, droppable: true);
                if (Number(level, "gain", at) is not decimal gain || (characterClass is null && !classless))
                {
                    continue;
                }

                List<string> boosts = [];
                if (level.TryGetProperty("boosts", out JsonElement boosted))
                {
                    foreach (JsonElement entry in boosted.ValueKind == JsonValueKind.Array ? boosted.EnumerateArray().ToList() : [boosted])
                    {
                        if (boosted.ValueKind == JsonValueKind.Array && entry.ValueKind == JsonValueKind.String
                            && _rules.Stats.TryGetValue(entry.GetString()!, out Stat? stat) && stat.IsAttribute)
                        {
                            boosts.Add(entry.GetString()!);
                        }
                        else
                        {
                            Error($"{at}.boosts", $"\"boosts\" must be an array of the attribute IDs boosted at this level, not {entry.GetRawText()}.");
                        }
                    }
                }

                Dictionary<string, decimal>? levelAttributes = null;
                if (level.TryGetProperty("attributes", out JsonElement levelAttrEl))
                {
                    if (levelAttrEl.ValueKind != JsonValueKind.Object)
                    {
                        Error($"{at}.attributes", "\"attributes\" must be an object mapping attribute IDs to numbers.");
                    }
                    else
                    {
                        levelAttributes = new Dictionary<string, decimal>(StringComparer.Ordinal);
                    }

                    foreach (JsonProperty entry in levelAttributes is null ? [] : levelAttrEl.EnumerateObject().ToList())
                    {
                        if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetDecimal(out decimal val))
                        {
                            Error($"{at}.attributes.{entry.Name}", "Attribute snapshot values must be numbers.");
                            continue;
                        }

                        levelAttributes![entry.Name] = val;
                    }
                }

                character.Levels.Add(new LevelTaken(characterClass, gain, features) { Boosts = boosts, Attributes = levelAttributes });
                if (characterClass is null)
                {
                    continue;
                }

                // A promotion can turn more levels into a class than it has.
                int? maxClassLevels = mode == ReadMode.Made ? CharacterRules.ClassMaxLevel(_rules, characterClass) : null;
                if (maxClassLevels is int cap && character.ClassLevels()[characterClass] > cap)
                {
                    Error(at, $"This would be level {cap + 1} of {characterClass.QualifiedId}, which has {cap}.");
                }
            }

            return _errors == before;
        }

        private void ReadLifepath(JsonElement root, Character character)
        {
            bool hasAge = root.TryGetProperty("age", out JsonElement age);
            bool hasTerms = root.TryGetProperty("career_terms", out JsonElement terms);
            if (character.Lifepath is null)
            {
                if (hasTerms)
                {
                    Error("$.lifepath", "A character with career_terms must name its lifepath definition.");
                }

                if (hasAge)
                {
                    if (age.ValueKind != JsonValueKind.Number || !age.TryGetInt32(out int plainAge) || plainAge < 0)
                    {
                        Error("$.age", "Character age must be a nonnegative whole number.");
                    }
                    else
                    {
                        character.Age = plainAge;
                    }
                }

                return;
            }

            int? recordedAge = null;
            if (!hasAge || age.ValueKind != JsonValueKind.Number || !age.TryGetInt32(out int years) || years < 0)
            {
                Error("$.age", "A lifepath character needs a nonnegative whole-number age.");
            }
            else
            {
                character.Age = years;
                recordedAge = years;
            }

            if (!hasTerms || terms.ValueKind != JsonValueKind.Array)
            {
                Error("$.career_terms", "A lifepath character needs career_terms: an array of recorded terms.");
                return;
            }

            int index = 0;
            int? previousAgeAfter = null;
            int startAge = character.Lifepath.Json.GetProperty("start_age").GetInt32();
            foreach (JsonElement term in terms.EnumerateArray())
            {
                string at = $"$.career_terms[{index}]";
                int expectedNumber = index + 1;
                index++;
                if (term.ValueKind != JsonValueKind.Object)
                {
                    Error(at, "Each career term must be an object with its career, ages, ranks, rolls, choices and results.");
                    continue;
                }

                if (Text(term, "career", at) is not string career
                    || Number(term, "number", at) is not decimal number
                    || Number(term, "age_before", at) is not decimal ageBefore
                    || Number(term, "age_after", at) is not decimal ageAfter
                    || Number(term, "rank_before", at) is not decimal rankBefore
                    || Number(term, "rank_after", at) is not decimal rankAfter
                    || FlagRequired(term, "ended", at) is not bool ended
                    || FlagRequired(term, "benefits_lost", at) is not bool benefitsLost)
                {
                    continue;
                }

                bool careerKnown = character.Lifepath.Json.GetProperty("careers").EnumerateArray().Any(candidate => candidate.GetProperty("id").GetString() == career);
                if (!careerKnown)
                {
                    Error($"{at}.career", $"'{career}' is not a career in {character.Lifepath.QualifiedId}; the term ledger must use one of {string.Join(", ", character.Lifepath.Json.GetProperty("careers").EnumerateArray().Select(candidate => candidate.GetProperty("id").GetString()))}.");
                }

                bool numberValid = TryWholeInt(number, 1, out int termNumber);
                if (!numberValid)
                {
                    Error($"{at}.number", "A career term number must be a positive whole number.");
                }

                bool ageBeforeValid = TryWholeInt(ageBefore, 0, out int termAgeBefore);
                bool ageAfterValid = TryWholeInt(ageAfter, 0, out int termAgeAfter);
                bool agesValid = ageBeforeValid && ageAfterValid;
                if (!agesValid || (ageAfterValid && termAgeAfter < termAgeBefore))
                {
                    Error(at, "A career term must have nonnegative whole-number ages, with age_after no less than age_before.");
                }

                bool rankBeforeValid = TryWholeInt(rankBefore, 0, out int termRankBefore);
                bool rankAfterValid = TryWholeInt(rankAfter, 0, out int termRankAfter);
                bool ranksValid = rankBeforeValid && rankAfterValid;
                if (!ranksValid)
                {
                    Error(at, "A career term must have nonnegative whole-number ranks.");
                }

                if (numberValid && termNumber != expectedNumber)
                {
                    Error($"{at}.number", $"Career term numbers must be sequential starting at 1; this term is numbered {termNumber}, expected {expectedNumber}.");
                }

                if (agesValid)
                {
                    if (expectedNumber == 1 && termAgeBefore != startAge)
                    {
                        Error($"{at}.age_before", $"The first career term must start at the lifepath start age {startAge}, not {termAgeBefore}.");
                    }
                    else if (previousAgeAfter is int previous && termAgeBefore != previous)
                    {
                        Error($"{at}.age_before", $"This career term starts at age {termAgeBefore}, but the previous term ends at age {previous}; term ages must be continuous.");
                    }

                    previousAgeAfter = termAgeAfter;
                }

                List<string> choices = Strings(term, "choices", at);
                List<string> results = Strings(term, "results", at);
                LifepathRoll? qualification = ReadLifepathRoll(term, "qualification", at);
                LifepathRoll? survival = ReadLifepathRoll(term, "survival", at);
                LifepathRoll? commission = ReadLifepathRoll(term, "commission", at);
                LifepathRoll? advancement = ReadLifepathRoll(term, "advancement", at);
                LifepathRoll? aging = ReadLifepathRoll(term, "aging", at);
                if (careerKnown && numberValid && agesValid && ranksValid)
                {
                    character.CareerTerms.Add(new LifepathTerm(career, termNumber, termAgeBefore, termAgeAfter, termRankBefore, termRankAfter, qualification, survival, commission, advancement, aging, ended, benefitsLost, choices, results));
                }
            }

            // Play changes an age after the last term; a ruleset with a creation.finalize hook may also override age at creation.
            bool hasFinalizeHook = _rules.Domains.HasHookHandlers(Sdk.RpgHooks.CreationFinalize, _rules.Scripts);
            if (mode == ReadMode.Made && !hasFinalizeHook && previousAgeAfter is int lastAge && recordedAge is int actualAge && actualAge != lastAge)
            {
                Error("$.age", $"The character age {actualAge} must equal the last career term's age_after {lastAge}.");
            }

            character.LifepathEnded = character.CareerTerms.Any(term => term.Ended) || character.CareerTerms.Count > 0;
        }

        private LifepathRoll? ReadLifepathRoll(JsonElement term, string name, string at)
        {
            if (!term.TryGetProperty(name, out JsonElement roll))
            {
                return null;
            }

            string path = $"{at}.{name}";
            if (roll.ValueKind != JsonValueKind.Object
                || Text(roll, "kind", path) is not string kind
                || Number(roll, "roll", path) is not decimal raw
                || Number(roll, "modifier", path) is not decimal modifier
                || Number(roll, "total", path) is not decimal total
                || Number(roll, "target", path) is not decimal target
                || FlagRequired(roll, "success", path) is not bool success)
            {
                Error(path, "A lifepath roll must contain kind, roll, modifier, total, target and success.");
                return null;
            }

            try
            {
                decimal expectedTotal = checked(raw + modifier);
                if (expectedTotal != total)
                {
                    Error($"{path}.total", $"A lifepath roll total must equal roll + modifier ({raw} + {modifier} = {expectedTotal}), but it is {total}.");
                }
            }
            catch (OverflowException)
            {
                Error($"{path}.total", "A lifepath roll's roll plus modifier is too large to calculate safely.");
            }

            return new LifepathRoll(kind, raw, modifier, total, target, success);
        }

        private static bool TryWholeInt(decimal value, int minimum, out int result)
        {
            if (value < minimum || value > int.MaxValue || value != decimal.Truncate(value))
            {
                result = 0;
                return false;
            }

            result = (int)value;
            return true;
        }

        private List<string> Strings(JsonElement root, string name, string at)
        {
            if (!root.TryGetProperty(name, out JsonElement values) || values.ValueKind != JsonValueKind.Array)
            {
                Error($"{at}.{name}", $"\"{name}\" must be an array of text.");
                return [];
            }

            List<string> result = [];
            int index = 0;
            foreach (JsonElement value in values.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String)
                {
                    Error($"{at}.{name}[{index}]", "The value must be text.");
                }
                else
                {
                    result.Add(value.GetString()!);
                }

                index++;
            }

            return result;
        }

        private bool? FlagRequired(JsonElement root, string name, string at)
        {
            if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                Error($"{at}.{name}", $"\"{name}\" must be true or false.");
                return null;
            }

            return value.GetBoolean();
        }

        /// <summary>"class_experience": each class's own experience, by class ID; only classes the character has.</summary>
        private void ReadClassExperience(JsonElement given, Character character)
        {
            if (given.ValueKind != JsonValueKind.Object)
            {
                Error("$.class_experience", "\"class_experience\" must be an object of experience by class ID.");
                return;
            }

            foreach (JsonProperty entry in given.EnumerateObject())
            {
                string at = $"$.class_experience.{entry.Name}";
                if (Resolve(entry.Name, at, DefinitionTypes.Class) is not Definition characterClass)
                {
                    continue;
                }

                if (!character.ClassLevels().ContainsKey(characterClass))
                {
                    Error(at, $"The character has no levels in {characterClass.QualifiedId}.");
                }
                else if (Number(given, entry.Name, "$.class_experience") is decimal points)
                {
                    character.ClassExperience[characterClass] = points;
                }
            }
        }

        private List<ModuleStamp> ReadModules(JsonElement root)
        {
            List<ModuleStamp> stamps = [];
            if (!root.TryGetProperty("modules", out JsonElement modules) || modules.ValueKind != JsonValueKind.Array)
            {
                Error("$.modules", "Missing \"modules\": the [{ \"id\", \"version\" }] list of modules the character was made under.");
                return stamps;
            }

            int index = 0;
            foreach (JsonElement entry in modules.EnumerateArray())
            {
                string at = $"$.modules[{index}]";
                index++;
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    Error(at, "Each modules entry must be an object { \"id\", \"version\" }.");
                    continue;
                }

                if (Text(entry, "id", at) is not string id
                    || Text(entry, "version", at) is not string versionText)
                {
                    continue;
                }

                if (!ModuleVersion.TryParse(versionText, out ModuleVersion version))
                {
                    Error($"{at}.version", $"'{versionText}' is not a module version.");
                    continue;
                }

                stamps.Add(new ModuleStamp(id, version));
            }

            List<ModuleStamp> loaded = loadedModules.ToList();
            List<string> differences = [];
            List<string> missing = [];
            foreach (ModuleStamp stamp in stamps)
            {
                ModuleStamp? match = loaded.FirstOrDefault(module => module.Id == stamp.Id);
                VersionRange.TryParse($"^{stamp.Version}", out VersionRange? compatible);
                if (match is null)
                {
                    differences.Add($"{stamp.Id} {stamp.Version} is not loaded");
                    missing.Add(stamp.Id);
                }
                else if (gone is null && !compatible!.Contains(match.Version))
                {
                    // Read on its own, a character refuses an incompatible version; inside a save, the save's module check warns about it.
                    differences.Add($"{stamp.Id} is {match.Version}, which is not compatible with {stamp.Version} (needs {compatible.Text})");
                }
            }

            if (differences.Count > 0)
            {
                Error("$.modules", $"The character needs modules that aren't loaded: {string.Join("; ", differences)}. Load the modules it lists: a set that requires them{(missing.Count > 0 ? $", or add extensions with --extension {string.Join(",", missing)}" : "")}.");
            }

            return stamps;
        }

        private void ReadAttributes(JsonElement root, Character character)
        {
            List<Definition> attributes = _rules.OfType(DefinitionTypes.Attribute).ToList();
            // Keep the file's order: it is the creation order the character was made with.
            if (!root.TryGetProperty("attributes", out JsonElement given) || given.ValueKind != JsonValueKind.Object)
            {
                Error("$.attributes", "Missing \"attributes\": an object of attribute scores.");
                return;
            }

            foreach (JsonProperty entry in given.EnumerateObject().Where(property => attributes.Any(attribute => attribute.Id == property.Name)))
            {
                if (Number(given, entry.Name, "$.attributes") is decimal score)
                {
                    character.Attributes[entry.Name] = score;
                }
            }

            // Without levels, what a definition's stats leave out is the attribute's default.
            foreach (Definition missing in attributes.Where(attribute => !given.TryGetProperty(attribute.Id, out _) && !LeavesOut(character.Template, attribute)))
            {
                Error("$.attributes", $"Missing attribute {missing.Id}.");
            }

            foreach (JsonProperty extra in given.EnumerateObject().Where(property => attributes.All(attribute => attribute.Id != property.Name)))
            {
                Error($"$.attributes.{extra.Name}", $"'{extra.Name}' is not an attribute of this module set.");
            }
        }

        private static bool LeavesOut(Definition? definition, Definition attribute) =>
            definition is not null && (!definition.TryGet("progression", out _) || definition.TryGet($"stats.{attribute.Id}", out _));

        /// <summary>Reads the tracks, conditions and their timers through the combatant state codec.</summary>
        private void ReadTracks(JsonElement root, Character character)
        {
            DurableCombatantState.Read(root, "$", _rules, Error, mode == ReadMode.Defined || !character.HasVitals ? (_, _) => { } : gone is null ? null : Gone).CopyInto(character.Durable);
            if (character.HasVitals && _rules.LevelTrack is Definition levelTrack && character.Tracks.TryGetValue(levelTrack.Id, out TrackValue? level) && level.Max is null)
            {
                Error($"$.tracks.{levelTrack.Id}", $"{levelTrack.Id} is built from level gains, so it needs \"max\".");
            }
        }

        private Dictionary<string, decimal> ReadBalances(JsonElement root)
        {
            Dictionary<string, decimal> balances = [];
            if (!root.TryGetProperty("balances", out JsonElement given))
            {
                return balances;
            }

            if (given.ValueKind != JsonValueKind.Object)
            {
                Error("$.balances", "\"balances\" must be an object mapping each declared currency ID to its carried amount.");
                return balances;
            }

            foreach (JsonProperty entry in given.EnumerateObject())
            {
                string at = $"$.balances.{entry.Name}";
                if (!_rules.Currencies.ContainsKey(entry.Name))
                {
                    Error(at, $"'{entry.Name}' is not a currency of this module set. Currencies: {(_rules.Currencies.Count == 0 ? "none" : string.Join(", ", _rules.Currencies.Keys))}.");
                    continue;
                }

                if (Number(given, entry.Name, "$.balances") is decimal amount)
                {
                    if (amount < 0)
                    {
                        Error(at, "A currency balance cannot be negative.");
                    }
                    else
                    {
                        balances[entry.Name] = amount;
                    }
                }
            }

            return balances;
        }

        private void ReadStatBonuses(JsonElement root, Character character)
        {
            if (!root.TryGetProperty("stat_bonuses", out JsonElement bonuses))
            {
                return;
            }

            if (bonuses.ValueKind != JsonValueKind.Object)
            {
                Error("$.stat_bonuses", "\"stat_bonuses\" must be an object of stat IDs and numbers.");
                return;
            }

            foreach (JsonProperty entry in bonuses.EnumerateObject())
            {
                string at = $"$.stat_bonuses.{entry.Name}";
                if (!_rules.Stats.ContainsKey(entry.Name))
                {
                    Error(at, $"'{entry.Name}' is not a stat of this module set.");
                    continue;
                }

                if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetDecimal(out decimal bonus))
                {
                    Error(at, "A stat bonus must be a number.");
                    continue;
                }

                character.StatBonuses[entry.Name] = bonus;
            }
        }

        private void ReadServices(JsonElement root, Character character)
        {
            if (!root.TryGetProperty("services", out JsonElement services))
            {
                return;
            }

            if (DataFields.First(field => field.Name == "services").Kind.ShapeError(services, "$.services") is string problem)
            {
                Error("$.services", problem);
                return;
            }

            foreach (JsonProperty service in services.EnumerateObject())
            {
                character.Services[service.Name] = new Domains.ServiceChange(
                    service.Value.TryGetProperty("on", out JsonElement on) ? on.GetBoolean() : null,
                    service.Value.TryGetProperty("stock", out JsonElement stock) ? stock.GetString() : null,
                    service.Value.TryGetProperty("till", out JsonElement till) ? till.GetString() : null);
            }
        }

        private void ReadAttitudes(JsonElement root, Character character)
        {
            if (root.TryGetProperty("faction", out JsonElement faction))
            {
                if (faction.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(faction.GetString()))
                {
                    Error("$.faction", "\"faction\" must be a faction's ID.");
                }
                else
                {
                    character.Faction = faction.GetString();
                }
            }

            if (!root.TryGetProperty("attitudes", out JsonElement list))
            {
                return;
            }

            if (list.ValueKind != JsonValueKind.Array)
            {
                Error("$.attitudes", "\"attitudes\" must be a list of { toward, attitude, reason }.");
                return;
            }

            int index = 0;
            foreach (JsonElement entry in list.EnumerateArray())
            {
                string at = $"$.attitudes[{index++}]";
                string? Text(string field) => entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                string? toward = Text("toward");
                if (!Characters.Attitudes.IsToward(toward))
                {
                    Error($"{at}.toward", $"\"toward\" must be {Characters.Attitudes.TowardForms}.");
                }
                else if (Characters.Attitudes.Named(Text("attitude")) is not Attitude attitude)
                {
                    Error($"{at}.attitude", $"\"attitude\" must be one of {string.Join(", ", Characters.Attitudes.Names)}.");
                }
                else
                {
                    bool untilCalm = entry.TryGetProperty("until_calm", out JsonElement calm) && calm.ValueKind == JsonValueKind.True;
                    character.Attitudes[toward!] = new PersonalAttitude(attitude, Text("reason"), untilCalm);
                }
            }
        }

        private void ReadKeyedModifiers(JsonElement root, Character character)
        {
            if (!root.TryGetProperty("keyed_modifiers", out JsonElement list))
            {
                return;
            }

            if (list.ValueKind != JsonValueKind.Array)
            {
                Error("$.keyed_modifiers", "\"keyed_modifiers\" must be a list of { source, scope, target, value }.");
                return;
            }

            int index = 0;
            foreach (JsonElement entry in list.EnumerateArray())
            {
                string at = $"$.keyed_modifiers[{index++}]";
                string? source = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("source", out JsonElement sourceEl) && sourceEl.ValueKind == JsonValueKind.String ? sourceEl.GetString() : null;
                string? scope = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("scope", out JsonElement scopeEl) && scopeEl.ValueKind == JsonValueKind.String ? scopeEl.GetString() : null;
                string? target = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("target", out JsonElement targetEl) && targetEl.ValueKind == JsonValueKind.String ? targetEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(source) || scope is not (KeyedModifier.StatScope or KeyedModifier.CheckScope) || string.IsNullOrWhiteSpace(target)
                    || !entry.TryGetProperty("value", out JsonElement valueEl) || valueEl.ValueKind != JsonValueKind.Number || !valueEl.TryGetDecimal(out decimal value))
                {
                    Error(at, "A keyed modifier needs a source text, a scope of \"stat\" or \"check\", a target and a number value.");
                    continue;
                }

                if (scope == KeyedModifier.StatScope ? !_rules.Stats.ContainsKey(target) : _rules.Find(DefinitionTypes.Check, target, out _) is null)
                {
                    Gone(at, $"'{target}' is not a {scope} of this module set; the modifier from '{source}' is left out.");
                    continue;
                }

                character.KeyedModifiers.Add(new KeyedModifier(source, scope, target, value));
            }
        }

        private void ReadSkillAllocations(JsonElement root, Character character)
        {
            if (!root.TryGetProperty("skill_allocations", out JsonElement allocations))
            {
                return;
            }

            if (allocations.ValueKind != JsonValueKind.Object)
            {
                Error("$.skill_allocations", "\"skill_allocations\" must be an object of stat IDs and profession/personal numbers.");
                return;
            }

            foreach (JsonProperty entry in allocations.EnumerateObject())
            {
                string at = $"$.skill_allocations.{entry.Name}";
                if (!_rules.Stats.TryGetValue(entry.Name, out Stat? stat))
                {
                    Error(at, $"'{entry.Name}' is not a stat of this module set.");
                    continue;
                }

                if (stat.IsAttribute)
                {
                    Error(at, $"'{entry.Name}' is an attribute; staged allocations must name derived skills.");
                    continue;
                }

                if (entry.Value.ValueKind != JsonValueKind.Object
                    || !entry.Value.TryGetProperty("profession", out JsonElement profession)
                    || !entry.Value.TryGetProperty("personal", out JsonElement personal)
                    || profession.ValueKind != JsonValueKind.Number
                    || personal.ValueKind != JsonValueKind.Number
                    || !profession.TryGetDecimal(out decimal professionPoints)
                    || !personal.TryGetDecimal(out decimal personalPoints)
                    || professionPoints < 0
                    || personalPoints < 0)
                {
                    Error(at, "A staged skill allocation needs nonnegative numeric profession and personal fields.");
                    continue;
                }

                character.SkillAllocations[entry.Name] = new SkillAllocation(entry.Name, professionPoints, personalPoints);
            }
        }

        private void ReadSkillPointOptions(JsonElement root, Character character)
        {
            character.SkillPointsCommitted = Flag(root, "skill_points_committed");
            if (!root.TryGetProperty("skill_point_options", out JsonElement options))
            {
                return;
            }

            if (options.ValueKind != JsonValueKind.Object)
            {
                Error("$.skill_point_options", "\"skill_point_options\" must be an object with profession, personal and skills.");
                return;
            }

            decimal? profession = Number(options, "profession", "$.skill_point_options");
            decimal? personal = Number(options, "personal", "$.skill_point_options");
            if (!options.TryGetProperty("skills", out JsonElement skills) || skills.ValueKind != JsonValueKind.Array)
            {
                Error("$.skill_point_options.skills", "\"skills\" must be an array of { \"id\", \"base\", \"current\", \"profession\" }.");
                return;
            }

            List<SkillPointOption> offered = [];
            int index = 0;
            foreach (JsonElement entry in skills.EnumerateArray())
            {
                string at = $"$.skill_point_options.skills[{index}]";
                index++;
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("id", out JsonElement id)
                    || id.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(id.GetString())
                    || Number(entry, "base", at) is not decimal baseChance
                    || Number(entry, "current", at) is not decimal current
                    || !entry.TryGetProperty("profession", out JsonElement allowed)
                    || (allowed.ValueKind != JsonValueKind.True && allowed.ValueKind != JsonValueKind.False))
                {
                    Error(at, "Each staged skill option needs text id, numeric base/current and a true/false profession field.");
                    continue;
                }

                offered.Add(new SkillPointOption(id.GetString()!, baseChance, current, allowed.GetBoolean()));
            }

            if (profession is decimal professionPoints && personal is decimal personalPoints && _errors == 0)
            {
                character.SkillPointData = new SkillPointOptions(professionPoints, personalPoints, offered);
            }
        }

        private void ReadSkillMarks(JsonElement root, Character character)
        {
            if (!root.TryGetProperty("skill_marks", out JsonElement marks))
            {
                return;
            }

            if (marks.ValueKind != JsonValueKind.Object)
            {
                Error("$.skill_marks", "\"skill_marks\" must be an object of stat IDs and whole numbers.");
                return;
            }

            foreach (JsonProperty entry in marks.EnumerateObject())
            {
                string at = $"$.skill_marks.{entry.Name}";
                if (!_rules.Stats.ContainsKey(entry.Name))
                {
                    Error(at, $"'{entry.Name}' is not a stat of this module set.");
                    continue;
                }

                if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt32(out int count) || count < 0)
                {
                    Error(at, "A skill mark count must be a nonnegative whole number.");
                    continue;
                }

                character.SkillMarks[entry.Name] = count;
            }
        }

        private void ReadRankedSkills(JsonElement root, Character character)
        {
            if (root.TryGetProperty("skill_points", out JsonElement pointsEl))
            {
                if (pointsEl.ValueKind != JsonValueKind.Number || !pointsEl.TryGetInt32(out int pts) || pts < 0)
                {
                    Error("$.skill_points", "\"skill_points\" must be a nonnegative whole number.");
                }
                else
                {
                    character.SkillPoints = pts;
                }
            }

            if (root.TryGetProperty("ranked_skills", out JsonElement rankedEl))
            {
                if (rankedEl.ValueKind != JsonValueKind.Object)
                {
                    Error("$.ranked_skills", "\"ranked_skills\" must be an object mapping skill IDs to { \"level\", \"tier\" }.");
                }
                else
                {
                    foreach (JsonProperty entry in rankedEl.EnumerateObject())
                    {
                        string at = $"$.ranked_skills.{entry.Name}";
                        if (entry.Value.ValueKind != JsonValueKind.Object
                            || !entry.Value.TryGetProperty("level", out JsonElement lvlEl) || lvlEl.ValueKind != JsonValueKind.Number || !lvlEl.TryGetInt32(out int level) || level < 1
                            || !entry.Value.TryGetProperty("tier", out JsonElement tierEl) || tierEl.ValueKind != JsonValueKind.Number || !tierEl.TryGetInt32(out int tier) || tier < 1)
                        {
                            Error(at, "Each ranked skill entry must be { \"level\": int >= 1, \"tier\": int >= 1 }.");
                            continue;
                        }

                        character.RankedSkills[entry.Name] = new RankedSkill(level, tier);
                    }
                }
            }

            if (root.TryGetProperty("promotions", out JsonElement promoEl))
            {
                if (promoEl.ValueKind != JsonValueKind.Array)
                {
                    Error("$.promotions", "\"promotions\" must be an array of class IDs.");
                }
                else
                {
                    foreach (JsonElement item in promoEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        {
                            character.PromotionHistory.Add(item.GetString()!);
                        }
                    }
                }
            }
        }

        private void ReadList(JsonElement root, string name, DefinitionType type, List<Definition> into, string at = "$", bool droppable = false)
        {
            if (!root.TryGetProperty(name, out JsonElement list))
            {
                return;
            }

            if (list.ValueKind != JsonValueKind.Array)
            {
                Error($"{at}.{name}", $"\"{name}\" must be an array of {type.Name} IDs.");
                return;
            }

            int index = 0;
            foreach (JsonElement entry in list.EnumerateArray())
            {
                string entryAt = $"{at}.{name}[{index}]";
                if (droppable && entry.ValueKind == JsonValueKind.String && _rules.Find(type, entry.GetString()!, out string? missing) is null)
                {
                    Gone(entryAt, missing!);
                }
                else if (Resolve(entry, entryAt, type) is Definition definition)
                {
                    into.Add(definition);
                }

                index++;
            }
        }

        /// <summary>Reads a pack's cells: item IDs, with null for an empty cell.</summary>
        private void ReadPack(JsonElement root, string name, Pack into)
        {
            if (!root.TryGetProperty(name, out JsonElement list))
            {
                return;
            }

            if (list.ValueKind != JsonValueKind.Array)
            {
                Error($"$.{name}", $"\"{name}\" must be an array of item IDs, with null for an empty cell.");
                return;
            }

            int cell = 0;
            foreach (JsonElement entry in list.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Null && ReadItemCopy(entry, $"$.{name}[{cell}]", _rules, Error, GoneOrError) is ItemCopy copy)
                {
                    into.Put(cell, copy);
                }

                cell++;
            }
        }

        private void ReadEquipment(JsonElement root, string name, ItemList into)
        {
            if (!root.TryGetProperty(name, out JsonElement list))
            {
                return;
            }

            if (list.ValueKind != JsonValueKind.Array)
            {
                Error($"$.{name}", $"\"{name}\" must be an array.");
                return;
            }

            int index = 0;
            foreach (JsonElement entry in list.EnumerateArray())
            {
                if (ReadItemCopy(entry, $"$.{name}[{index}]", _rules, Error, GoneOrError) is ItemCopy copy)
                {
                    into.Add(copy);
                }

                index++;
            }
        }

        private Definition? Reference(JsonElement root, string name, DefinitionType type, string at = "$")
        {
            if (!root.TryGetProperty(name, out JsonElement value))
            {
                Error(at, $"Missing \"{name}\": a {type.Name} ID.");
                return null;
            }

            return Resolve(value, $"{at}.{name}", type);
        }

        /// <summary>
        /// <c>look.&lt;name&gt;</c>, an object of strings: empty when it is left
        /// out, null (with an error at its path) when it has another shape.
        /// </summary>
        private Dictionary<string, string>? Strings(JsonElement look, string name, string shape, string example)
        {
            Dictionary<string, string> read = new(StringComparer.Ordinal);
            if (!look.TryGetProperty(name, out JsonElement value))
            {
                return read;
            }

            if (value.ValueKind != JsonValueKind.Object)
            {
                Error($"$.look.{name}", $"look.{name} must be {shape}, such as {{\"<key>\": {example}}}.");
                return null;
            }

            bool ok = true;
            foreach (JsonProperty entry in value.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.String)
                {
                    Error($"$.look.{name}.{entry.Name}", $"look.{name}.{entry.Name} must be a string, such as {example}.");
                    ok = false;
                    continue;
                }

                read[entry.Name] = entry.Value.GetString()!;
            }

            return ok ? read : null;
        }

        /// <summary>The character's look: a figure sheet and wardrobe choices that sheet declares.</summary>
        private void ReadLook(JsonElement root, Character character)
        {
            if (!root.TryGetProperty("look", out JsonElement look))
            {
                return;
            }

            if (look.ValueKind != JsonValueKind.Object)
            {
                Error("$.look", "look must be an object: {\"sprite\": ..., \"choices\": {...}, \"palette\": {...}}.");
                return;
            }

            Definition? sprite = null;
            if (look.TryGetProperty("sprite", out JsonElement reference))
            {
                if (Resolve(reference, "$.look.sprite", DefinitionTypes.Asset) is not Definition asset)
                {
                    return;
                }

                sprite = asset;
            }

            Dictionary<string, string>? choices = Strings(look, "choices", "an object of wardrobe slot to choice ID", "\"rogue\"");
            Dictionary<string, string>? palette = Strings(look, "palette", "an object of material zone to colour", "\"#c8a040\"");
            if (choices is null || palette is null)
            {
                return;
            }

            CharacterLook read = new(sprite, choices, palette.Count > 0 ? palette : null);
            List<(string Path, string Message)> wrong = CharacterFigure.LookProblems(_rules, character, read);
            foreach ((string path, string message) in wrong)
            {
                Error(path, message);
            }

            if (wrong.Count == 0)
            {
                character.Look = read;
            }
        }

        private Definition? Resolve(JsonElement value, string at, DefinitionType type)
        {
            if (value.ValueKind != JsonValueKind.String)
            {
                Error(at, $"Expected a {type.Name} ID.");
                return null;
            }

            return Resolve(value.GetString()!, at, type);
        }

        private Definition? Resolve(string reference, string at, DefinitionType type)
        {
            Definition? found = _rules.Find(type, reference, out string? problem);
            if (found is null)
            {
                Error(at, problem!);
            }

            return found;
        }

        private string? Text(JsonElement element, string name, string at = "$")
        {
            if (!element.TryGetProperty(name, out JsonElement value))
            {
                Error(at, $"Missing \"{name}\" (text).");
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                Error($"{at}.{name}", $"\"{name}\" must be text.");
                return null;
            }

            return value.GetString();
        }

        private decimal? Number(JsonElement element, string name, string at = "$")
        {
            if (element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal number))
            {
                return number;
            }

            Error($"{at}.{name}", $"\"{name}\" must be a number.");
            return null;
        }

        /// <summary>An optional true/false field; false when it is left out.</summary>
        private bool Flag(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out JsonElement value))
            {
                return false;
            }

            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                Error($"$.{name}", $"\"{name}\" must be true or false.");
                return false;
            }

            return value.GetBoolean();
        }

        private CombatControlMode? ReadCombatControl(JsonElement root)
        {
            if (!root.TryGetProperty("combat_control", out JsonElement value))
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                Error("$.combat_control", "\"combat_control\" must be automatic or manual.");
                return null;
            }

            return value.GetString() switch
            {
                "automatic" => CombatControlMode.Automatic,
                "manual" => CombatControlMode.Manual,
                _ => InvalidCombatControl(),
            };
        }

        private CombatControlMode? InvalidCombatControl()
        {
            Error("$.combat_control", "\"combat_control\" must be automatic or manual.");
            return null;
        }

        private void Error(string jsonPath, string message)
        {
            // An import goes on without the value, so its problems don't refuse the character.
            if (mode != ReadMode.Import)
            {
                _errors++;
            }

            error(prefix + jsonPath[1..], message);
        }

        /// <summary>A definition the modules no longer have, left out of the character with a warning; refused when this read takes no warnings.</summary>
        private void Gone(string jsonPath, string message)
        {
            if (gone is null)
            {
                Error(jsonPath, message);
                return;
            }

            gone(prefix + jsonPath[1..], message);
        }

        private void GoneOrError(string jsonPath, string message) => Gone(jsonPath, message);
    }
}
