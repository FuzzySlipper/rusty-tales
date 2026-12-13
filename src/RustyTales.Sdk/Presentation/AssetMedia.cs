using System.Text.Json;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Sdk.Presentation;

/// <summary>Core-free helpers reading an asset definition's media kind and texture sampling mode.</summary>
public static class AssetMedia
{
    public const string Nearest = "nearest";
    public const string Linear = "linear";

    public static string MediaOf(IDefinition asset) =>
        string.Equals(asset.Type.Name, "vignette", StringComparison.Ordinal)
            ? "vignette"
            : asset.Json.GetProperty("media").GetString()!;

    public static string SamplingOf(IDefinition asset) =>
        asset.Json.TryGetProperty("sampling", out JsonElement sampling)
            ? sampling.GetString()!
            : Nearest;
}
