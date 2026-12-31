using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Characters;

/// <summary>One decoupled equipment attachment currently mounted on a character's socket.</summary>
public sealed record EquippedAttachment(string Socket, Definition Attachment, Definition Item, Definition? FxOverride = null);

/// <summary>
/// What a character's figure wears: the sheet it is drawn with, each wardrobe
/// choice by param with what chose it, the puppet param values those choices
/// set on that sheet's puppet, any decoupled socket attachments from
/// equipped items, and the palette colours its look paints.
/// </summary>
public sealed record FigureDress(
    Definition Sheet,
    IReadOnlyList<WornChoice> Worn,
    IReadOnlyDictionary<string, int> Params,
    IReadOnlyList<EquippedAttachment>? Attachments = null,
    IReadOnlyDictionary<string, string>? Palette = null)
{
    public IReadOnlyList<EquippedAttachment> MountedAttachments => Attachments ?? [];

    /// <summary>The colours the character paints over its figure's own palette, by zone; empty when it paints none.</summary>
    public IReadOnlyDictionary<string, string> Colors => Palette ?? FigurePalette.Empty;
}

/// <summary>One wardrobe choice on a figure: the param, the choice, and the item that put it on (null for the character's own look).</summary>
public sealed record WornChoice(string Param, string Choice, Definition? Item);

/// <summary>
/// Dresses character figures. A character is drawn with its look's sheet, or
/// else its class figure's; it wears its look's choices, and each equipped
/// item with a figure's "wears" puts its choices on in their place (the first
/// such item in the equipment wins a param). Choices become puppet params
/// through the sheet's "wardrobe": the nth choice sets its param to n.
/// </summary>
public static class CharacterFigure
{
    /// <summary>The sheet <paramref name="character"/>'s figure is drawn with, or null when nothing draws it.</summary>
    public static Definition? SheetOf(RuleSet rules, Character character)
    {
        if (character.Look?.Sprite is Definition own)
        {
            return own;
        }

        if (character.Template is Definition template && rules.Figures.TryGetValue(template, out Definition? templateSprite))
        {
            return templateSprite;
        }

        return character.Class is Definition characterClass && rules.Figures.TryGetValue(characterClass, out Definition? sprite) ? sprite : null;
    }

    /// <summary>
    /// The subject definition (character template or class) whose <c>figure</c> definition supplied
    /// <see cref="SheetOf"/>, or <see langword="null"/> when the character's own look sprite (or nothing) supplied it.
    /// </summary>
    public static Definition? FigureSubjectOf(RuleSet rules, Character character)
    {
        if (character.Look?.Sprite is not null)
        {
            return null;
        }

        if (character.Template is Definition template && rules.Figures.ContainsKey(template))
        {
            return template;
        }

        return character.Class is Definition characterClass && rules.Figures.ContainsKey(characterClass) ? characterClass : null;
    }

    /// <summary>
    /// The figure <paramref name="character"/> is drawn as, or null when nothing draws it.
    /// When <paramref name="preferredItem"/> is set (for example, the active slot from <c>area.continuous.hotbar_slots</c>),
    /// it claims sockets (such as <c>hand_r</c>) and wardrobe params before other equipped items.
    /// </summary>
    public static FigureDress? Dress(RuleSet rules, Character character, Definition? preferredItem = null)
    {
        if (SheetOf(rules, character) is not Definition sheet)
        {
            return null;
        }

        Dictionary<string, WornChoice> worn = [];
        foreach ((string param, string choice) in character.Look?.Choices ?? new Dictionary<string, string>())
        {
            worn[param] = new WornChoice(param, choice, null);
        }

        HashSet<string> byItem = [];
        HashSet<string> claimedSockets = new(StringComparer.Ordinal);
        List<EquippedAttachment> attachments = [];

        IEnumerable<Definition> orderedEquipment = preferredItem is not null
            && character.Equipment.Contains(preferredItem)
            ? character.Equipment.Where(i => i == preferredItem).Concat(character.Equipment.Where(i => i != preferredItem))
            : character.Equipment;

        foreach (Definition item in orderedEquipment)
        {
            if (rules.Wears.TryGetValue(item, out IReadOnlyDictionary<string, string>? wears))
            {
                foreach ((string param, string choice) in wears)
                {
                    if (byItem.Add(param))
                    {
                        worn[param] = new WornChoice(param, choice, item);
                    }
                }
            }

            if (rules.ItemAttachments.TryGetValue(item, out IReadOnlyList<RuleSet.ItemAttachmentBinding>? itemAtts))
            {
                foreach (RuleSet.ItemAttachmentBinding binding in itemAtts)
                {
                    if (claimedSockets.Add(binding.Socket))
                    {
                        attachments.Add(new EquippedAttachment(binding.Socket, binding.Attachment, item, binding.FxOverride));
                    }
                }
            }
        }

        Dictionary<string, IReadOnlyList<string>> wardrobe = Wardrobe(sheet);
        Dictionary<string, int> values = [];
        List<WornChoice> shown = [];
        foreach (WornChoice choice in worn.Values.OrderBy(choice => choice.Param, StringComparer.Ordinal))
        {
            int index = wardrobe.TryGetValue(choice.Param, out IReadOnlyList<string>? names) ? IndexOf(names, choice.Choice) : -1;
            if (index >= 0)
            {
                values[choice.Param] = index + 1;
                shown.Add(choice);
            }
        }

        return new FigureDress(sheet, shown, values, attachments, character.Look?.Palette);
    }

    /// <summary>
    /// How <paramref name="character"/> is dressed while drawn with <paramref name="sheet"/>: as ever when that is the
    /// figure they have, or null when it is one that a schedule or a script gave them.
    /// </summary>
    public static FigureDress? DressIn(RuleSet rules, Character character, Definition sheet) =>
        SheetOf(rules, character) == sheet ? Dress(rules, character) : null;

    /// <summary>A sheet's wardrobe: each param's choices in order (empty when it has none).</summary>
    public static Dictionary<string, IReadOnlyList<string>> Wardrobe(Definition sheet)
    {
        Dictionary<string, IReadOnlyList<string>> wardrobe = [];
        if (sheet.Json.TryGetProperty("wardrobe", out JsonElement declared))
        {
            foreach (JsonProperty param in declared.EnumerateObject())
            {
                wardrobe[param.Name] = param.Value.EnumerateArray().Select(choice => choice.GetString()!).ToList();
            }
        }

        return wardrobe;
    }

    /// <summary>
    /// Gives a character a look: <paramref name="sprite"/> (a figure sheet, or
    /// null to keep the class figure's) wearing <paramref name="choices"/>.
    /// Problems name what doesn't fit.
    /// </summary>
    public static bool SetLook(RuleSet rules, Character character, string? sprite, IReadOnlyDictionary<string, string> choices, List<ModuleDiagnostic> problems)
    {
        Definition? sheet = null;
        if (sprite is not null)
        {
            if (rules.Find(DefinitionTypes.Asset, sprite, out string? missing) is not Definition found)
            {
                problems.Add(new ModuleDiagnostic("character.look", missing!));
                return false;
            }

            sheet = found;
        }

        CharacterLook look = new(sheet, new Dictionary<string, string>(choices), character.Look?.Palette);
        List<(string Path, string Message)> wrong = LookProblems(rules, character, look);
        foreach ((string path, string message) in wrong)
        {
            problems.Add(new ModuleDiagnostic("character.look", message, JsonPath: path));
        }

        if (wrong.Count > 0)
        {
            return false;
        }

        character.Look = look;
        return true;
    }

    /// <summary>
    /// Paints <paramref name="colors"/> on <paramref name="character"/>'s
    /// figure, keeping its sheet and wardrobe choices: each colour replaces its
    /// zone's, and an empty one clears the zone back to the figure's own
    /// colour. <paramref name="clear"/> first drops every colour the character
    /// paints. Problems name a colour that isn't <c>#rrggbb</c>.
    /// </summary>
    public static bool SetPalette(Character character, IReadOnlyDictionary<string, string> colors, bool clear, List<ModuleDiagnostic> problems)
    {
        Dictionary<string, string> palette = clear ? new(StringComparer.Ordinal) : new(character.Look?.Colors ?? FigurePalette.Empty, StringComparer.Ordinal);
        foreach ((string zone, string color) in colors)
        {
            if (color.Length == 0)
            {
                palette.Remove(zone);
            }
            else if (FigurePalette.Problem(color) is string wrong)
            {
                problems.Add(new ModuleDiagnostic("character.palette", wrong, JsonPath: $"$.palette.{zone}"));
            }
            else
            {
                palette[zone] = color;
            }
        }

        if (problems.Count > 0)
        {
            return false;
        }

        CharacterLook look = (character.Look ?? new CharacterLook(null, new Dictionary<string, string>())) with { Palette = palette.Count == 0 ? null : palette };
        character.Look = look.Sprite is null && look.Choices.Count == 0 && look.Palette is null ? null : look;
        return true;
    }

    /// <summary>
    /// What is wrong with <paramref name="look"/> for <paramref name="character"/>,
    /// by JSON path under the character: its sprite must fill a figure slot,
    /// each choice must be in the wardrobe of the sheet it will be drawn with,
    /// and each palette colour must be <c>#rrggbb</c>.
    /// </summary>
    public static List<(string Path, string Message)> LookProblems(RuleSet rules, Character character, CharacterLook look)
    {
        List<(string Path, string Message)> problems = [];
        if (look.Sprite is Definition sprite && Media.Problem("figure", sprite) is string notFigure)
        {
            problems.Add(("$.look.sprite", notFigure));
            return problems;
        }

        foreach ((string zone, string color) in look.Colors)
        {
            if (FigurePalette.Problem(color) is string wrong)
            {
                problems.Add(($"$.look.palette.{zone}", wrong));
            }
        }

        if (look.Choices.Count == 0)
        {
            return problems;
        }

        Definition? sheet = look.Sprite
            ?? (character.Template is Definition template && rules.Figures.TryGetValue(template, out Definition? templateDrawn) ? templateDrawn : null)
            ?? (character.Class is Definition characterClass && rules.Figures.TryGetValue(characterClass, out Definition? drawn) ? drawn : null);
        if (sheet is null)
        {
            problems.Add(("$.look.choices", "Wardrobe choices need a sheet to wear them: give the look a \"sprite\", or give the character's class a figure."));
            return problems;
        }

        Dictionary<string, IReadOnlyList<string>> wardrobe = Wardrobe(sheet);
        foreach ((string param, string choice) in look.Choices)
        {
            if (!wardrobe.TryGetValue(param, out IReadOnlyList<string>? names))
            {
                string parameters = wardrobe.Count == 0 ? $"{sheet.QualifiedId} has no \"wardrobe\"." : $"Its wardrobe params: {string.Join(", ", wardrobe.Keys)}.";
                problems.Add(($"$.look.choices.{param}", $"'{param}' is not a wardrobe param of {sheet.QualifiedId}. {parameters}"));
            }
            else if (IndexOf(names, choice) < 0)
            {
                problems.Add(($"$.look.choices.{param}", $"{sheet.QualifiedId} has no {param} '{choice}'. Its {param} choices: {string.Join(", ", names)}."));
            }
        }

        return problems;
    }

    private static int IndexOf(IReadOnlyList<string> names, string choice)
    {
        for (int index = 0; index < names.Count; index++)
        {
            if (names[index] == choice)
            {
                return index;
            }
        }

        return -1;
    }
}
