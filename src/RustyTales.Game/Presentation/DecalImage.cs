using System.Text.Json.Nodes;
using Rusty.Engine;

namespace RustyTales.Presentation;

/// <summary>
/// The camera's one decal image. The pinned Engine samples one decal colour atlas per camera view, so every
/// decal in view shows that image (rusty-engine #11971). The first decal placed picks it; while any decal holds
/// it, a decal on another image isn't placed, and the view reports that once per image. When the last decal
/// goes, the next one picks again. Area fx, prefabs, combat impacts and the fx preview all place through this.
/// </summary>
internal sealed class DecalImage(IEngineContext engine)
{
    private readonly Dictionary<ulong, string> _placed = [];
    private readonly HashSet<string> _reported = [];
    private readonly List<string> _warnings = [];

    /// <summary>The image the view's decals show, or null when no decal is placed.</summary>
    public string? Image { get; private set; }

    /// <summary>The images whose decals weren't drawn because <see cref="Image"/> held the view.</summary>
    public IReadOnlyCollection<string> NotDrawn => _reported;

    /// <summary>Records <paramref name="decalId"/> as placed on <paramref name="image"/> and returns true, or returns false when the view holds another image.</summary>
    public bool Place(ulong decalId, RenderResource texture, string image)
    {
        if (Image is null)
        {
            engine.CameraView.SetDecalAtlas(new DecalAtlasRequest(texture, default, default));
            Image = image;
        }
        else if (Image != image)
        {
            if (_reported.Add(image))
            {
                _warnings.Add($"A decal on {image} isn't drawn: this view shows {Image}, and the Engine draws one decal image per view (rusty-engine #11971).");
            }

            return false;
        }

        _placed[decalId] = image;
        return true;
    }

    /// <summary>Forgets a decal that was removed; the last one to go frees the view's image.</summary>
    public void Removed(ulong decalId)
    {
        if (_placed.Remove(decalId) && _placed.Count == 0)
        {
            engine.CameraView.SetDecalAtlas(new DecalAtlasRequest(default, default, default));
            Image = null;
            _reported.Clear();
        }
    }

    /// <summary>The warnings since the last call, for the session log.</summary>
    public List<string> TakeWarnings()
    {
        List<string> taken = [.. _warnings];
        _warnings.Clear();
        return taken;
    }

    public JsonObject Readout() => new()
    {
        ["image"] = Image,
        ["placed"] = _placed.Count,
        ["notDrawn"] = new JsonArray([.. _reported.Order(StringComparer.Ordinal).Select(image => (JsonNode?)image)]),
    };
}
