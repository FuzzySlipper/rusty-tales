using System.Text.Json;

namespace RustyTales.Core.Domains;

/// <summary>
/// Reads the optional fields of a script operation, whose kinds were checked before it ran
/// (<see cref="Kernel.Definitions.Field.ShapeError"/>). A field left out, null or of another kind (where a field takes more
/// than one) reads as null.
/// </summary>
internal static class OperationJson
{
    public static string? OptionalText(this JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static bool? OptionalBoolean(this JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    public static int? OptionalInt32(this JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    public static double? OptionalDouble(this JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    public static decimal? OptionalDecimal(this JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetDecimal() : null;
}
