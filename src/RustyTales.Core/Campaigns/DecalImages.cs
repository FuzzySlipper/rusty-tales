using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// The decal images an area's view needs. The pinned Engine draws one decal image per camera view
/// (rusty-engine #11971), so an area's authored fx decals and its script-stamped decals share one image
/// until it can draw several: the rule set refuses authored data that needs two, and <c>set_decal</c>
/// refuses a stamp that would add a second.
/// </summary>
public static class DecalImages
{
    public const string EngineLimit = "the Engine draws one decal image per view (rusty-engine #11971)";

    /// <summary>The distinct image assets <paramref name="fx"/>'s decals name, in order.</summary>
    public static List<Definition> OfFx(RuleSet rules, Definition fx)
    {
        List<Definition> images = [];
        if (!fx.Json.TryGetProperty("decals", out JsonElement decals) || decals.ValueKind != JsonValueKind.Array)
        {
            return images;
        }

        for (int index = 0; index < decals.GetArrayLength(); index++)
        {
            if (rules.TryReference(fx, $"$.decals[{index}].asset") is Definition image && !images.Contains(image))
            {
                images.Add(image);
            }
        }

        return images;
    }

    /// <summary>
    /// The fx an area shows on its own (its atmosphere fx, or the campaign's it inherits, and its cells'
    /// prop and cell fx) that put decals down, each with the JSON path naming it on its owner.
    /// </summary>
    public static List<(Definition Fx, Definition Owner, string Path)> AuthoredFx(RuleSet rules, Definition area, Definition? campaign)
    {
        List<(Definition Fx, Definition Owner, string Path)> found = [];
        void Add(Definition owner, string path)
        {
            if (rules.TryReference(owner, path) is Definition fx && OfFx(rules, fx).Count > 0)
            {
                found.Add((fx, owner, path));
            }
        }

        ResolvedAreaAtmosphere atmosphere = AreaAtmosphereResolver.Resolve(area, campaign);
        if (atmosphere.FxOwner is Definition fxOwner && atmosphere.Fx is JsonElement areaFx && areaFx.ValueKind == JsonValueKind.Array)
        {
            for (int index = 0; index < areaFx.GetArrayLength(); index++)
            {
                Add(fxOwner, $"$.atmosphere.fx[{index}]");
            }
        }

        if (area.Json.TryGetProperty("cells", out JsonElement cells) && cells.ValueKind == JsonValueKind.Array)
        {
            int cellIndex = 0;
            foreach (JsonElement cell in cells.EnumerateArray())
            {
                if (cell.TryGetProperty("prop", out JsonElement prop) && prop.ValueKind == JsonValueKind.Object && prop.TryGetProperty("fx", out _))
                {
                    Add(area, $"$.cells[{cellIndex}].prop.fx");
                }

                if (cell.TryGetProperty("fx", out JsonElement cellFx) && cellFx.ValueKind == JsonValueKind.Array)
                {
                    for (int index = 0; index < cellFx.GetArrayLength(); index++)
                    {
                        Add(area, $"$.cells[{cellIndex}].fx[{index}].fx");
                    }
                }

                cellIndex++;
            }
        }

        return found;
    }

    /// <summary>
    /// A decal image other than <paramref name="image"/> that <paramref name="area"/> already shows (from its
    /// authored fx or another stamp than <paramref name="exceptStamp"/>), with what put it there; null when none.
    /// </summary>
    public static (Definition Image, string Source)? OtherIn(RuleSet rules, CampaignState state, Definition area, Definition image, string? exceptStamp)
    {
        foreach ((Definition fx, Definition _, string _) in AuthoredFx(rules, area, state.Campaign))
        {
            if (OfFx(rules, fx).FirstOrDefault(other => other != image) is Definition other)
            {
                return (other, $"its fx {fx.QualifiedId}");
            }
        }

        string prefix = BoardObjects.KeyOf(area.QualifiedId, "");
        foreach ((string key, ScriptDecal stamp) in state.Features.ScriptDecals)
        {
            if (key == exceptStamp || !key.StartsWith(prefix, StringComparison.Ordinal)
                || rules.Find(DefinitionTypes.Fx, stamp.Fx, out _) is not Definition fx)
            {
                continue;
            }

            if (OfFx(rules, fx).FirstOrDefault(other => other != image) is Definition other)
            {
                return (other, $"the stamp \"{key[prefix.Length..]}\" ({fx.QualifiedId})");
            }
        }

        return null;
    }
}
