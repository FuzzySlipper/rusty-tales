using System.Text.RegularExpressions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Core.Authoring;

/// <summary>
/// Which definitions a module set's scripts name, from the scripts the set
/// loaded. A script names one with its whole ID, qualified or its own module's
/// local one, or with a text put together around part of it: <c>`room_${n}`</c>
/// names every event of its module that starts with <c>room_</c>.
/// </summary>
internal sealed class ScriptNames
{
    private readonly List<(string Module, IReadOnlySet<string> Constants, List<Regex> Computed)> _modules = [];

    private readonly List<string> _choosers = [];

    public ScriptNames(ModuleSet set)
    {
        foreach (LoadedModule loaded in set.LoadOrder.Where(loaded => loaded.Manifest.Scripts is not null))
        {
            string module = loaded.Manifest.Id;
            if (set.Rules!.Scripts.FindModule(module)?.Program.Texts() is not ScriptTexts texts)
            {
                // Loading reported why; what its scripts name isn't known.
                _choosers.Add(module);
                continue;
            }

            List<IReadOnlyList<string>> ids = texts.Computed.Where(parts => parts.All(IsIdText)).ToList();
            _modules.Add((module, texts.Constants, ids.Where(NamesPart).Select(Pattern).ToList()));
            if (texts.OpenFields.Contains("event") || ids.Any(parts => !NamesPart(parts) && parts.Any(part => part.Contains(':'))))
            {
                _choosers.Add(module);
            }
        }
    }

    /// <summary>Whether a script picks an event by a value the graph can't read, so one nothing else names may still run.</summary>
    public bool ChooseEvents => _choosers.Count > 0;

    /// <summary>The modules whose scripts do, for a message.</summary>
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
