using System.Text.RegularExpressions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Core.Authoring;

/// <summary>
/// Which definitions a module set's scripts name, from the scripts the set
/// loaded. A script names one with its whole ID, qualified or its own module's
/// local one, or with a text put together around part of it: <c>`room_${n}`</c>
/// names every event of its module that starts with <c>room_</c>. Where a
/// script gives a field that names a definition a text with nothing of its ID
/// written out, it picks one as it runs, and the graph can't tell which.
/// </summary>
internal sealed class ScriptNames
{
    private readonly List<(string Module, IReadOnlySet<string> Constants, List<Regex> Computed)> _modules = [];

    private readonly SortedSet<string> _choosers = new(StringComparer.Ordinal);

    private readonly HashSet<string> _picked = new(StringComparer.Ordinal);

    private readonly DomainRegistry _domains;

    private readonly HashSet<string> _eventFields;

    public ScriptNames(ModuleSet set)
    {
        _domains = set.Rules!.Domains;
        _eventFields = _domains.ScriptOperations.Select(operation => operation.Shape).Concat(EventShapes(_domains))
            .Append(DefinitionTypes.Event)
            .SelectMany(shape => EventFieldsOf(shape.Fields))
            .ToHashSet(StringComparer.Ordinal);
        foreach (LoadedModule loaded in set.LoadOrder.Where(loaded => loaded.Manifest.Scripts is not null))
        {
            string module = loaded.Manifest.Id;
            if (set.Rules!.Scripts.FindModule(module)?.Program.Texts() is not ScriptTexts texts)
            {
                // Loading reported why; what its scripts name isn't known.
                _choosers.Add(module);
                _picked.UnionWith([DefinitionTypes.Event.Name, DefinitionTypes.Area.Name, DefinitionTypes.Encounter.Name]);
                continue;
            }

            _modules.Add((module, texts.Constants, texts.Computed.Where(parts => parts.All(IsIdText) && NamesPart(parts)).Select(Pattern).ToList()));
            foreach (ScriptChangingField field in texts.ChangingFields.Where(field => field.Parts.All(IsIdText) && !NamesPart(field.Parts)))
            {
                if (TypePicked(field) is string type)
                {
                    _choosers.Add(module);
                    _picked.Add(type);
                }
            }
        }
    }

    /// <summary>Whether a script picks a definition of <paramref name="type"/> (an event, an area to travel to or an encounter) by a value the graph can't read.</summary>
    public bool Pick(DefinitionType type) => _picked.Contains(type.Name);

    /// <summary>The modules whose scripts pick something, for a message.</summary>
    public string Choosers => string.Join(", ", _choosers);

    /// <summary>The first module whose scripts name <paramref name="definition"/>, or null.</summary>
    public string? Naming(Definition definition)
    {
        foreach ((string module, IReadOnlySet<string> constants, List<Regex> computed) in _modules)
        {
            bool own = definition.Module == module;
            if (constants.Contains(definition.QualifiedId)
                || (own && constants.Contains(definition.Id))
                || computed.Any(pattern => pattern.IsMatch(definition.QualifiedId) || (own && pattern.IsMatch(definition.Id))))
            {
                return module;
            }
        }

        return null;
    }

    /// <summary>
    /// The type of definition a field names: from its operation or event kind,
    /// or, in an object that says neither (an option of a menu), by the field's
    /// name when some operation or event kind has an event there.
    /// </summary>
    private string? TypePicked(ScriptChangingField field)
    {
        DefinitionType? shape = field.Op is not null
            ? _domains.ScriptOperations.FirstOrDefault(operation => operation.Shape.Name == field.Op)?.Shape
            : EventShapes(_domains).FirstOrDefault(kind => kind.Name == field.Kind);
        if (shape is null)
        {
            return _eventFields.Contains(field.Name) ? DefinitionTypes.Event.Name : null;
        }

        string? type = shape.Fields.Concat(field.Op is null ? DefinitionTypes.Event.Fields : [])
            .Where(declared => declared.Name == field.Name)
            .Select(declared => (declared.Kind as ReferenceKind)?.DefinitionType)
            .FirstOrDefault(named => named is not null);

        // An area counts where the party travels to it, which takes an entry.
        return type == DefinitionTypes.Event.Name || type == DefinitionTypes.Encounter.Name
            || (type == DefinitionTypes.Area.Name && shape.Fields.Any(declared => declared.Name == "entry"))
            ? type
            : null;
    }

    private static IEnumerable<DefinitionType> EventShapes(DomainRegistry domains) =>
        EventTypes.All.Concat(domains.KindsOf(DefinitionTypes.Event.Name).Select(kind => kind.Shape));

    private static IEnumerable<string> EventFieldsOf(IEnumerable<Field> fields) => fields.SelectMany(field => EventFieldsOf(field.Name, field.Kind));

    private static IEnumerable<string> EventFieldsOf(string name, FieldKind kind) => kind switch
    {
        ReferenceKind reference when reference.DefinitionType == DefinitionTypes.Event.Name => [name],
        OrNullKind value => EventFieldsOf(name, value.Inner),
        ListKind list => EventFieldsOf(name, list.Item),
        ObjectKind value => EventFieldsOf(value.Fields),
        _ => [],
    };

    private static bool IsIdText(string part) => part.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '_' or '-' or '.' or ':');

    /// <summary>Whether the constant parts hold some of the local ID, not only a module's.</summary>
    private static bool NamesPart(IReadOnlyList<string> parts)
    {
        string text = string.Join(' ', parts);
        return text[(text.LastIndexOf(':') + 1)..].Any(char.IsAsciiLetterOrDigit);
    }

    private static Regex Pattern(IReadOnlyList<string> parts) =>
        new($"^{string.Join(".*", parts.Select(Regex.Escape))}$", RegexOptions.CultureInvariant);
}
