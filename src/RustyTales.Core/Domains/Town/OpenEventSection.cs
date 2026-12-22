using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>A town service the party is inside: the event that opened it, or null while it is closed.</summary>
public class OpenEvent
{
    public Definition? Open { get; set; }
}

/// <summary>The section of a service that keeps nothing but which event is open.</summary>
public sealed class OpenEventSection(string id, string kind) : OpenEventSection<OpenEvent>(id, kind);

/// <summary>
/// <c>{ "open"?: "module:event" }</c>: the event of <paramref name="kind"/>
/// that opened a town service, left out while it is closed. An event the
/// modules no longer have, or one of another kind, is dropped with a warning
/// and the service is closed. A service with more to save adds its own fields.
/// </summary>
public abstract class OpenEventSection<T>(string id, string kind) : StateSection<T>
    where T : OpenEvent, new()
{
    public override string Id => id;

    public override int Version => 1;

    /// <summary>The fields a service saves besides <c>open</c>.</summary>
    protected virtual IReadOnlyList<string> OwnFields => [];

    public override T Create() => new();

    public override void Write(Utf8JsonWriter writer, T state)
    {
        if (state.Open is Definition open)
        {
            writer.WriteString("open", open.QualifiedId);
        }

        WriteOwn(writer, state);
    }

    public override T Read(JsonElement json, StateReadContext context)
    {
        T state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$", $"The {id} state must be an object {{ \"open\"? }}.");
            return state;
        }

        List<string> fields = ["open", .. OwnFields];
        foreach (JsonProperty property in json.EnumerateObject().Where(property => !fields.Contains(property.Name)))
        {
            context.Dropped($"$.{property.Name}", $"'{property.Name}' is not a {id} field. Fields: {string.Join(", ", fields)}.");
        }

        if (json.TryGetProperty("open", out JsonElement open))
        {
            if (open.ValueKind != JsonValueKind.String)
            {
                context.Dropped("$.open", $"open must be the ID of the {kind} event the party is inside.");
            }
            else if (CampaignContext.RulesOf(context.Definitions).Find(DefinitionTypes.Event, open.GetString()!, out string? problem) is not Definition evt)
            {
                context.Dropped("$.open", problem!);
            }
            else if (evt.Json.GetProperty("kind").GetString() != kind)
            {
                context.Dropped("$.open", $"{evt.QualifiedId} is no longer a {kind} event.");
            }
            else
            {
                state.Open = evt;
            }
        }

        ReadOwn(json, state, context);
        return state;
    }

    protected virtual void WriteOwn(Utf8JsonWriter writer, T state)
    {
    }

    /// <summary>Reads the service's own fields; <see cref="OpenEvent.Open"/> is already set.</summary>
    protected virtual void ReadOwn(JsonElement json, T state, StateReadContext context)
    {
    }
}
