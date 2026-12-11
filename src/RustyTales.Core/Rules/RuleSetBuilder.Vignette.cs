using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    private void CheckVignette(Definition vignette)
    {
        ModuleKind kind = _manifests[vignette.Module].Kind;
        if (kind == ModuleKind.Ruleset)
        {
            Error(vignette, "vignette.module-kind", "$",
                $"Vignette '{vignette.QualifiedId}' lives in ruleset module '{vignette.Module}'. Rulesets carry no art; move vignettes to an assets, extension, or campaign module.");
        }

        if (vignette.Json.TryGetProperty("duration", out JsonElement durEl) && durEl.GetDouble() <= 0)
        {
            Error(vignette, "vignette.duration", "$.duration", "Vignette duration must be > 0 seconds.");
        }

        if (vignette.Json.TryGetProperty("fade_in", out JsonElement fadeInEl) && fadeInEl.GetDouble() < 0)
        {
            Error(vignette, "vignette.fade", "$.fade_in", "Vignette fade_in must be >= 0 seconds.");
        }

        if (vignette.Json.TryGetProperty("fade_out", out JsonElement fadeOutEl) && fadeOutEl.GetDouble() < 0)
        {
            Error(vignette, "vignette.fade", "$.fade_out", "Vignette fade_out must be >= 0 seconds.");
        }

        if (_rules.References.TryGetValue((vignette, "$.fallback"), out Definition? fallback))
        {
            if (fallback.Type != DefinitionTypes.Asset || Media.MediaOf(fallback) is not ("image" or "sheet"))
            {
                Error(vignette, "vignette.fallback", "$.fallback",
                    $"Vignette fallback '{fallback.QualifiedId}' must be an image or sheet asset (not a video or nested vignette).");
            }
        }

        if (!vignette.Json.TryGetProperty("layers", out JsonElement layers) || layers.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        int count = layers.GetArrayLength();
        if (count < 1 || count > 8)
        {
            Error(vignette, "vignette.layers", "$.layers",
                $"Vignette '{vignette.QualifiedId}' must declare between 1 and 8 layers (got {count}).");
            return;
        }

        int index = 0;
        foreach (JsonElement layer in layers.EnumerateArray())
        {
            string lPath = $"$.layers[{index}]";
            if (_rules.References.TryGetValue((vignette, $"{lPath}.asset"), out Definition? layerAsset))
            {
                if (layerAsset.Type != DefinitionTypes.Asset || Media.MediaOf(layerAsset) is not ("image" or "sheet"))
                {
                    Error(vignette, "vignette.layer-asset", $"{lPath}.asset",
                        $"Vignette layer asset '{layerAsset.QualifiedId}' must be an image or sheet asset (videos and nested vignettes cannot be used as layers).");
                }
            }

            if (layer.TryGetProperty("depth", out JsonElement depthEl))
            {
                double depth = depthEl.GetDouble();
                if (depth < 0 || depth > 1)
                {
                    Error(vignette, "vignette.layer-depth", $"{lPath}.depth", $"Layer depth must be between 0 and 1 (got {depth}).");
                }
            }

            if (layer.TryGetProperty("zoom_from", out JsonElement zfEl) && zfEl.GetDouble() <= 0)
            {
                Error(vignette, "vignette.layer-zoom", $"{lPath}.zoom_from", "Layer zoom_from must be > 0.");
            }

            if (layer.TryGetProperty("zoom_to", out JsonElement ztEl) && ztEl.GetDouble() <= 0)
            {
                Error(vignette, "vignette.layer-zoom", $"{lPath}.zoom_to", "Layer zoom_to must be > 0.");
            }

            if (layer.TryGetProperty("opacity_from", out JsonElement ofEl) && (ofEl.GetDouble() < 0 || ofEl.GetDouble() > 1))
            {
                Error(vignette, "vignette.layer-opacity", $"{lPath}.opacity_from", "Layer opacity_from must be between 0 and 1.");
            }

            if (layer.TryGetProperty("opacity_to", out JsonElement otEl) && (otEl.GetDouble() < 0 || otEl.GetDouble() > 1))
            {
                Error(vignette, "vignette.layer-opacity", $"{lPath}.opacity_to", "Layer opacity_to must be between 0 and 1.");
            }

            if (layer.TryGetProperty("delay", out JsonElement delayEl) && delayEl.GetDouble() < 0)
            {
                Error(vignette, "vignette.layer-delay", $"{lPath}.delay", "Layer delay must be >= 0 seconds.");
            }

            index++;
        }
    }

    private void CheckAssetPortraitMaps(Definition asset)
    {
        bool isVisualStill = Media.MediaOf(asset) is "image" or "sheet";

        if (asset.Json.TryGetProperty("portrait_states", out JsonElement states) && states.ValueKind == JsonValueKind.Object)
        {
            if (!isVisualStill)
            {
                Error(asset, "asset.portrait-states", "$.portrait_states",
                    "Only image or sheet assets may declare \"portrait_states\".");
            }
            else
            {
                foreach (JsonProperty entry in states.EnumerateObject())
                {
                    string path = $"$.portrait_states.{entry.Name}";
                    if (string.IsNullOrWhiteSpace(entry.Name))
                    {
                        Error(asset, "asset.portrait-states", path, "Portrait state key must not be empty.");
                        continue;
                    }

                    if (_rules.References.TryGetValue((asset, path), out Definition? target)
                        && (target.Type != DefinitionTypes.Asset || Media.MediaOf(target) is not ("image" or "sheet")))
                    {
                        Error(asset, "asset.portrait-states", path,
                            $"Portrait state '{entry.Name}' must reference an image or sheet asset (got {target.Type.Name} '{target.QualifiedId}').");
                    }
                }
            }
        }

        if (asset.Json.TryGetProperty("wardrobe_portraits", out JsonElement wardrobe) && wardrobe.ValueKind == JsonValueKind.Object)
        {
            if (!isVisualStill)
            {
                Error(asset, "asset.wardrobe-portraits", "$.wardrobe_portraits",
                    "Only image or sheet assets may declare \"wardrobe_portraits\".");
            }
            else
            {
                foreach (JsonProperty entry in wardrobe.EnumerateObject())
                {
                    string path = $"$.wardrobe_portraits.{entry.Name}";
                    if (!entry.Name.Contains('=', StringComparison.Ordinal))
                    {
                        Error(asset, "asset.wardrobe-portraits", path,
                            $"Wardrobe portrait key '{entry.Name}' must use \"param=choice\" syntax (for example \"outfit=plate\" or \"head=braided\").");
                        continue;
                    }

                    if (_rules.References.TryGetValue((asset, path), out Definition? target)
                        && (target.Type != DefinitionTypes.Asset || Media.MediaOf(target) is not ("image" or "sheet")))
                    {
                        Error(asset, "asset.wardrobe-portraits", path,
                            $"Wardrobe portrait '{entry.Name}' must reference an image or sheet asset (got {target.Type.Name} '{target.QualifiedId}').");
                    }
                }
            }
        }
    }

    private void CheckFigurePortraits(Definition figure, Definition subject)
    {
        if (_rules.References.TryGetValue((figure, "$.portrait"), out Definition? portrait))
        {
            if (portrait.Type != DefinitionTypes.Asset || Media.MediaOf(portrait) is not ("image" or "sheet"))
            {
                Error(figure, "figure.portrait", "$.portrait",
                    $"Figure portrait '{portrait.QualifiedId}' must be an image or sheet asset.");
            }
            else
            {
                _rules.FigurePortraits[subject] = portrait;
            }
        }

        if (figure.Json.TryGetProperty("portrait_states", out JsonElement states) && states.ValueKind == JsonValueKind.Object)
        {
            Dictionary<string, Definition> map = new(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty entry in states.EnumerateObject())
            {
                string path = $"$.portrait_states.{entry.Name}";
                if (_rules.References.TryGetValue((figure, path), out Definition? target))
                {
                    if (target.Type != DefinitionTypes.Asset || Media.MediaOf(target) is not ("image" or "sheet"))
                    {
                        Error(figure, "figure.portrait-states", path,
                            $"Figure portrait state '{entry.Name}' must reference an image or sheet asset.");
                    }
                    else
                    {
                        map[entry.Name] = target;
                    }
                }
            }

            if (map.Count > 0)
            {
                _rules.FigurePortraitStates[subject] = map;
            }
        }

        if (figure.Json.TryGetProperty("wardrobe_portraits", out JsonElement wardrobe) && wardrobe.ValueKind == JsonValueKind.Object)
        {
            Dictionary<string, Definition> map = new(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty entry in wardrobe.EnumerateObject())
            {
                string path = $"$.wardrobe_portraits.{entry.Name}";
                if (!entry.Name.Contains('=', StringComparison.Ordinal))
                {
                    Error(figure, "figure.wardrobe-portraits", path,
                        $"Wardrobe portrait key '{entry.Name}' must use \"param=choice\" syntax (for example \"outfit=plate\").");
                    continue;
                }

                if (_rules.References.TryGetValue((figure, path), out Definition? target))
                {
                    if (target.Type != DefinitionTypes.Asset || Media.MediaOf(target) is not ("image" or "sheet"))
                    {
                        Error(figure, "figure.wardrobe-portraits", path,
                            $"Figure wardrobe portrait '{entry.Name}' must reference an image or sheet asset.");
                    }
                    else
                    {
                        map[entry.Name] = target;
                    }
                }
            }

            if (map.Count > 0)
            {
                _rules.FigureWardrobePortraits[subject] = map;
            }
        }
    }
}
