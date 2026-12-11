using System.Text.Encodings.Web;
using System.Text.Json;
using RustyTales.Kernel.Modules;

namespace RustyTales.Sdk;

/// <summary>
/// A domain's part of the saved game: its own typed state, written and read
/// by its own codec, under its ID and schema version. Saves record every
/// section's version; loading refuses a missing, unknown or different one.
/// A section can be written and read on its own, without the rest of a save
/// (<see cref="StateSections"/>).
/// </summary>
public interface IStateSection
{
    /// <summary>The section's key in saves, normally the domain's ID.</summary>
    string Id { get; }

    /// <summary>The section's schema version. Raise it when <see cref="Write"/> changes; old saves are then refused, not converted.</summary>
    int Version { get; }

    /// <summary>A new game's state.</summary>
    object Create();

    void Write(Utf8JsonWriter writer, object state);

    /// <summary>Reads the section's JSON object; problems go to <paramref name="context"/>, and the returned state is then not used.</summary>
    object Read(JsonElement json, StateReadContext context);
}

/// <summary>A section whose state is a <typeparamref name="T"/>.</summary>
public abstract class StateSection<T> : IStateSection
    where T : class
{
    public abstract string Id { get; }

    public abstract int Version { get; }

    public abstract T Create();

    /// <summary>Writes the state's fields into the section's object (already started).</summary>
    public abstract void Write(Utf8JsonWriter writer, T state);

    public abstract T Read(JsonElement json, StateReadContext context);

    object IStateSection.Create() => Create();

    void IStateSection.Write(Utf8JsonWriter writer, object state) => Write(writer, (T)state);

    object IStateSection.Read(JsonElement json, StateReadContext context) => Read(json, context);
}

/// <summary>
/// What a section reads against: the loaded definitions, where to report
/// problems (which refuse the save) and where to report what the section
/// leaves out because the modules no longer have it (warnings; a problem
/// when the reader takes none).
/// </summary>
public sealed class StateReadContext(IDefinitionLookup definitions, string location, string sectionPath, List<ModuleDiagnostic> problems, List<ModuleDiagnostic>? warnings = null)
{
    private readonly int _before = problems.Count;

    public IDefinitionLookup Definitions => definitions;

    /// <summary>Whether a problem has been reported while reading this section.</summary>
    public bool Failed => problems.Count > _before;

    /// <summary>Reports a problem at <paramref name="localPath"/> (<c>$</c> is the section's own object).</summary>
    public void Error(string localPath, string message)
    {
        string path = localPath == "$" ? sectionPath : sectionPath + localPath[1..];
        problems.Add(new ModuleDiagnostic("save.section", message, null, location, path));
    }

    /// <summary>Reports something the save names that the loaded definitions no longer have, which the section leaves out.</summary>
    public void Dropped(string localPath, string message)
    {
        if (warnings is null)
        {
            Error(localPath, message);
            return;
        }

        string path = localPath == "$" ? sectionPath : sectionPath + localPath[1..];
        warnings.Add(new ModuleDiagnostic("save.dropped", $"{message} The save goes on without it.", null, location, path));
    }
}

/// <summary>
/// The running game's domain state: one object per registered section. The
/// owner of the running game (the RPG's campaign state) holds one.
/// </summary>
public sealed class DomainState
{
    private readonly Dictionary<string, object> _sections;

    private DomainState(Dictionary<string, object> sections)
    {
        _sections = sections;
    }

    /// <summary>A new game's state for every section <paramref name="registry"/> has.</summary>
    public static DomainState New(DomainRegistry registry)
    {
        return new DomainState(registry.Sections.ToDictionary(section => section.Id, section => section.Create(), StringComparer.Ordinal));
    }

    internal static DomainState From(Dictionary<string, object> sections) => new(sections);

    /// <summary>The state of <paramref name="section"/>.</summary>
    /// <exception cref="InvalidOperationException">The section isn't registered with the registry this state was made for.</exception>
    public T Get<T>(StateSection<T> section)
        where T : class
    {
        return _sections.TryGetValue(section.Id, out object? state)
            ? (T)state
            : throw new InvalidOperationException($"State section '{section.Id}' isn't registered.");
    }

    /// <summary>The state of <paramref name="section"/>, or null when no domain registered it: a module set that leaves that domain out.</summary>
    public T? Find<T>(StateSection<T> section)
        where T : class
    {
        return _sections.TryGetValue(section.Id, out object? state) ? (T)state : null;
    }

    internal object Get(string id) => _sections[id];

    internal void Set(string id, object state) => _sections[id] = state;
}

/// <summary>Writes and reads domain state sections: inside a save's <c>sections</c> object, or one section on its own.</summary>
public static class StateSections
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Writes every section as <c>"id": { "version": n, "state": { ... } }</c>, in registration order.</summary>
    public static void WriteAll(Utf8JsonWriter writer, DomainRegistry registry, DomainState state)
    {
        foreach (IStateSection section in registry.Sections)
        {
            writer.WritePropertyName(section.Id);
            WriteOne(writer, section, state.Get(section.Id));
        }
    }

    /// <summary>Reads a save's <c>sections</c> object: every registered section must be there at its version, and nothing else.</summary>
    public static DomainState? ReadAll(JsonElement sections, string sectionsPath, DomainRegistry registry, IDefinitionLookup definitions, string location, List<ModuleDiagnostic> problems, List<ModuleDiagnostic>? warnings = null)
    {
        int before = problems.Count;
        if (sections.ValueKind != JsonValueKind.Object)
        {
            problems.Add(new ModuleDiagnostic("save.section", "sections must be an object mapping each domain state section to { version, state }.", null, location, sectionsPath));
            return null;
        }

        Dictionary<string, object> read = new(StringComparer.Ordinal);
        foreach (JsonProperty property in sections.EnumerateObject())
        {
            if (registry.Sections.FirstOrDefault(section => section.Id == property.Name) is null)
            {
                string known = registry.Sections.Count == 0 ? "none" : string.Join(", ", registry.Sections.Select(section => section.Id));
                problems.Add(new ModuleDiagnostic(
                    "save.section",
                    $"The save has state for '{property.Name}', which no domain in this tales registers (sections: {known}). It was made by a build with another domain baked in.",
                    null,
                    location,
                    $"{sectionsPath}.{property.Name}"));
            }
        }

        foreach (IStateSection section in registry.Sections)
        {
            string path = $"{sectionsPath}.{section.Id}";
            if (!sections.TryGetProperty(section.Id, out JsonElement entry))
            {
                problems.Add(new ModuleDiagnostic("save.section", $"The save has no state for '{section.Id}' (version {section.Version}). It was made by a build without that domain.", null, location, path));
                continue;
            }

            if (ReadOne(entry, section, definitions, location, path, problems, warnings) is object state)
            {
                read[section.Id] = state;
            }
        }

        return problems.Count > before ? null : DomainState.From(read);
    }

    /// <summary>One section on its own, as JSON: what a remote seat would send instead of a whole save.</summary>
    public static byte[] Write(IStateSection section, object state)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream, WriterOptions))
        {
            WriteOne(writer, section, state);
        }

        return stream.ToArray();
    }

    /// <summary>Reads one section written by <see cref="Write"/>.</summary>
    public static object? Read(ReadOnlyMemory<byte> json, IStateSection section, IDefinitionLookup definitions, string location, List<ModuleDiagnostic> problems)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return ReadOne(document.RootElement, section, definitions, location, "$", problems, null);
    }

    private static void WriteOne(Utf8JsonWriter writer, IStateSection section, object state)
    {
        writer.WriteStartObject();
        writer.WriteNumber("version", section.Version);
        writer.WriteStartObject("state");
        section.Write(writer, state);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static object? ReadOne(JsonElement entry, IStateSection section, IDefinitionLookup definitions, string location, string path, List<ModuleDiagnostic> problems, List<ModuleDiagnostic>? warnings)
    {
        if (entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("version", out JsonElement version)
            || version.ValueKind != JsonValueKind.Number
            || !entry.TryGetProperty("state", out JsonElement state)
            || state.ValueKind != JsonValueKind.Object)
        {
            problems.Add(new ModuleDiagnostic("save.section", $"'{section.Id}' must be {{ \"version\": {section.Version}, \"state\": {{ ... }} }}.", null, location, path));
            return null;
        }

        if (!version.TryGetInt32(out int saved) || saved != section.Version)
        {
            problems.Add(new ModuleDiagnostic(
                "save.section",
                $"'{section.Id}' state is version {version.GetRawText()}; this tales reads version {section.Version}. Saves aren't converted between versions.",
                null,
                location,
                $"{path}.version"));
            return null;
        }

        StateReadContext context = new(definitions, location, $"{path}.state", problems, warnings);
        object read = section.Read(state, context);
        return context.Failed ? null : read;
    }
}
