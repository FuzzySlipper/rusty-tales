using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>A town service the party is inside: the event that opened it, or null while it is closed.</summary>
public sealed class OpenEvent
{
    public Definition? Open { get; set; }

    /// <summary>Optional per-event last restock/refresh day (used by shops with <c>restock_days</c>).</summary>
    public Dictionary<string, decimal> LastRestockDays { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// <c>{ "open"?: "module:event" }</c>: the event of <paramref name="kind"/>
/// that opened a town service, left out while it is closed. An event the
/// modules no longer have, or one of another kind, is dropped with a warning
/// and the service is closed.
/// </summary>
public sealed class OpenEventSection(string id, string kind) : StateSection<OpenEvent>
{
    public override string Id => id;

    public override int Version => 1;

    public override OpenEvent Create() => new();

    public override void Write(Utf8JsonWriter writer, OpenEvent state)
    {
        if (state.Open is Definition open)
        {
            writer.WriteString("open", open.QualifiedId);
        }

        if (state.LastRestockDays.Count > 0)
        {
            writer.WriteStartObject("restocked");
            foreach ((string key, decimal day) in state.LastRestockDays.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                writer.WriteNumber(key, day);
            }

            writer.WriteEndObject();
        }
    }

    public override OpenEvent Read(JsonElement json, StateReadContext context)
    {
        OpenEvent state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$", $"The {id} state must be an object {{ \"open\"? }}.");
            return state;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => property.Name is not ("open" or "restocked")))
        {
            context.Dropped($"$.{property.Name}", $"'{property.Name}' is not a {id} field. Fields: open, restocked.");
        }

        if (json.TryGetProperty("restocked", out JsonElement restockedEl) && restockedEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in restockedEl.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetDecimal(out decimal day))
                {
                    state.LastRestockDays[entry.Name] = day;
                }
            }
        }

        if (!json.TryGetProperty("open", out JsonElement open))
        {
            return state;
        }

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

        return state;
    }
}
