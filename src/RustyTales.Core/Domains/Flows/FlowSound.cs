using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Domains.Flows;

/// <summary>A loop heard at a place while something there smokes, runs or burns.</summary>
/// <param name="Id">The qualified ID of the <c>asset</c> or <c>sound_bank</c> it is.</param>
/// <param name="Range">World units from which it is silent.</param>
public sealed record FlowSound(string Id, double Volume, double Pitch, double Range, string? Rolloff, string? Acoustics)
{
    private const double DefaultVolume = 0.85, DefaultPitch = 1, DefaultRange = 8;

    /// <summary>A field that is one, with the fields of a prop's sound.</summary>
    internal static Field Field(string name, string description) => new(
        name,
        new ObjectKind([.. DefinitionTypes.PropSoundFieldKind.Fields.Where(field => field.Name != "offset").Select(field => field.Name == "sound" ? field with { Description = "The audio asset or sound_bank that loops." } : field)]),
        false,
        description);

    internal static FlowSound? Of(JsonElement owner, string field, FlowNames names) =>
        owner.TryGetProperty(field, out JsonElement json)
            ? new FlowSound(
                names($"{field}.sound", json.GetProperty("sound").GetString()!),
                json.OptionalDouble("volume") ?? DefaultVolume,
                json.OptionalDouble("pitch") ?? DefaultPitch,
                json.OptionalDouble("range") ?? DefaultRange,
                json.OptionalText("rolloff"),
                json.OptionalText("acoustics"))
            : null;

    internal void Write(Utf8JsonWriter writer, string field)
    {
        writer.WriteStartObject(field);
        writer.WriteString("sound", Id);
        writer.WriteNumber("volume", Volume);
        writer.WriteNumber("pitch", Pitch);
        writer.WriteNumber("range", Range);
        if (Rolloff is not null)
        {
            writer.WriteString("rolloff", Rolloff);
        }

        if (Acoustics is not null)
        {
            writer.WriteString("acoustics", Acoustics);
        }

        writer.WriteEndObject();
    }
}
