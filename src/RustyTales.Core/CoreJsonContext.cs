using System.Text.Json;
using System.Text.Json.Serialization;
using RustyTales.Core.Authoring;
using RustyTales.Core.Authoring.Frua;
using RustyTales.Core.Authoring.Uaf;
using RustyTales.Core.Combat;

namespace RustyTales.Core;

[JsonSerializable(typeof(CombatContinuationState))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(CombatContinuationState))]
internal sealed partial class CoreIndentedJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(ReviewDocument))]
[JsonSerializable(typeof(FruaConversionReport))]
[JsonSerializable(typeof(UafConversionReport))]
internal sealed partial class CoreCamelIndentedJsonContext : JsonSerializerContext;
