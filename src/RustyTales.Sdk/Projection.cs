using System.Text.Json.Nodes;

namespace RustyTales.Sdk;

/// <summary>
/// A domain's part of the session projection the UI and agents read: one
/// top-level key and its JSON, or null when the domain has nothing to show.
/// Projections read state; they never change it or roll.
/// </summary>
public sealed record ProjectionSlice(string Key, Func<DomainContext, JsonNode?> Project, string? ScriptType = null);
