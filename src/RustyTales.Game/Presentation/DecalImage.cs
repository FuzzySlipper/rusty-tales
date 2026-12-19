using System.Text.Json.Nodes;
using Rusty.Engine;

namespace RustyTales.Presentation;

/// <summary>
/// Tracks the decal images currently placed in the view across area fx, prefabs, combat impacts,
/// and the fx preview. Each <see cref="DecalRequest"/> supplies its own <see cref="DecalAtlasRequest"/>
/// (rusty-engine #11971), so any number of distinct decal images can render simultaneously in one view.
/// </summary>
internal sealed class DecalImage(IEngineContext engine)
{
    private readonly IEngineContext _engine = engine;
    private readonly Dictionary<ulong, string> _placed = [];

    /// <summary>The first distinct image currently placed in the view, or null when no decal is placed.</summary>
    public string? Image => _placed.Values.Order(StringComparer.Ordinal).FirstOrDefault();

    /// <summary>All distinct decal images currently placed in the view.</summary>
    public IReadOnlyList<string> Images => _placed.Values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>Images left undrawn (always empty now that the Engine supports per-decal images).</summary>
    public IReadOnlyCollection<string> NotDrawn => [];

    /// <summary>Records <paramref name="decalId"/> as placed on <paramref name="image"/>.</summary>
    public bool Place(ulong decalId, RenderResource texture, string image)
    {
        _ = _engine;
        _ = texture;
        _placed[decalId] = image;
        return true;
    }

    /// <summary>Forgets a decal that was removed.</summary>
    public void Removed(ulong decalId)
    {
        _placed.Remove(decalId);
    }

    /// <summary>The warnings since the last call, for the session log.</summary>
    public List<string> TakeWarnings() => [];

    public JsonObject Readout()
    {
        IReadOnlyList<string> images = Images;
        return new()
        {
            ["image"] = images.Count > 0 ? images[0] : null,
            ["images"] = new JsonArray([.. images.Select(image => (JsonNode?)image)]),
            ["placed"] = _placed.Count,
            ["notDrawn"] = new JsonArray(),
        };
    }
}
