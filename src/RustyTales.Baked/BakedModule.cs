namespace RustyTales.Baked;

/// <summary>A module whose native domain this build bakes in: its ID and version, and the domain's class.</summary>
public sealed record BakedModule(string Id, string Version, string Domain);
