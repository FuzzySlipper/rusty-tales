using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Random;

namespace RustyTales.Sdk;

/// <summary>
/// A domain-owned kind of character state. Its definition fields describe the
/// optional block an author supplies; its codec owns the saved state. The
/// script view is a read-only description of that state.
/// </summary>
public interface ICharacterCapability
{
    string Id { get; }

    int Version { get; }

    DefinitionType Shape { get; }

    ScriptRecord ScriptView { get; }

    void CheckDefinition(IDefinition definition, JsonElement block, Action<string, string> report);

    void CreateInto(IDefinition definition, JsonElement block, IDefinitionLookup definitions, DiceRoller dice, CharacterCapabilityValues values);

    void Write(Utf8JsonWriter writer, object state);

    void ReadInto(JsonElement json, IDefinitionLookup definitions, Action<string, string> error, Action<string, string> dropped, CharacterCapabilityValues values);

    void CopyInto(object state, CharacterCapabilityValues values);

    ScriptArg ViewField(object state, string field);
}

/// <summary>A character capability whose saved state has one domain-owned type.</summary>
public abstract class CharacterCapability<T> : ICharacterCapability where T : class
{
    public abstract string Id { get; }

    public abstract int Version { get; }

    /// <summary>The fields and example of this capability's definition block.</summary>
    public abstract DefinitionType Shape { get; }

    public abstract ScriptRecord ScriptView { get; }

    /// <summary>Additional checks on the block after its declared fields have been checked.</summary>
    public virtual void CheckDefinition(IDefinition definition, JsonElement block, Action<string, string> report)
    {
    }

    /// <summary>Creates state for a character from its declared block using the character's seeded dice.</summary>
    public abstract T Create(IDefinition definition, JsonElement block, IDefinitionLookup definitions, DiceRoller dice);

    /// <summary>Writes the state's fields into an already-started JSON object.</summary>
    public abstract void Write(Utf8JsonWriter writer, T state);

    /// <summary>Reads saved state. Report paths relative to the state's object, starting with <c>$</c>.</summary>
    public abstract T Read(JsonElement json, IDefinitionLookup definitions, Action<string, string> error, Action<string, string> dropped);

    /// <summary>Copies mutable state when a character definition becomes an instance.</summary>
    public abstract T Copy(T state);

    /// <summary>One field of <see cref="ScriptView"/>, by name. A script reads each when it asks for it, so make only that one.</summary>
    public abstract ScriptArg ViewField(T state, string field);

    void ICharacterCapability.CreateInto(IDefinition definition, JsonElement block, IDefinitionLookup definitions, DiceRoller dice, CharacterCapabilityValues values) =>
        values.Set(this, Create(definition, block, definitions, dice));

    void ICharacterCapability.Write(Utf8JsonWriter writer, object state) => Write(writer, (T)state);

    void ICharacterCapability.ReadInto(JsonElement json, IDefinitionLookup definitions, Action<string, string> error, Action<string, string> dropped, CharacterCapabilityValues values) =>
        values.Set(this, Read(json, definitions, error, dropped));

    void ICharacterCapability.CopyInto(object state, CharacterCapabilityValues values) => values.Set(this, Copy((T)state));

    ScriptArg ICharacterCapability.ViewField(object state, string field) => ViewField((T)state, field);
}

/// <summary>One character's optional, typed capability slots.</summary>
public sealed class CharacterCapabilityValues
{
    private readonly SortedDictionary<string, (ICharacterCapability Capability, object State)> _values = new(StringComparer.Ordinal);

    /// <summary>The attached capabilities and their states, in ID order.</summary>
    public IEnumerable<(ICharacterCapability Capability, object State)> All => _values.Values;

    /// <summary>Returns an attached state without creating one, or null when absent.</summary>
    public T? Find<T>(CharacterCapability<T> capability) where T : class =>
        _values.TryGetValue(capability.Id, out var value) ? (T)value.State : null;

    public void Set<T>(CharacterCapability<T> capability, T state) where T : class =>
        _values[capability.Id] = (capability, state);

    public bool Remove(ICharacterCapability capability) => _values.Remove(capability.Id);

    /// <summary>Makes <paramref name="destination"/> hold these states, each copied by the domain it belongs to.</summary>
    public void CopyInto(CharacterCapabilityValues destination)
    {
        destination._values.Clear();
        foreach ((ICharacterCapability capability, object state) in _values.Values)
        {
            capability.CopyInto(state, destination);
        }
    }

    /// <summary>Whether the capability is attached. Nothing of its state is read.</summary>
    public bool Has(string id) => _values.ContainsKey(id);

    /// <summary>One field of an attached capability's script view, or null when it isn't attached.</summary>
    public ScriptArg? ViewField(string id, string field) =>
        _values.TryGetValue(id, out var value) ? value.Capability.ViewField(value.State, field) : null;
}
