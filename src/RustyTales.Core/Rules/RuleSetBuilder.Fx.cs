using System.Text.Json;
using System.Text.RegularExpressions;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    private void CheckFx(Definition fx)
    {
        ModuleKind kind = _manifests[fx.Module].Kind;
        if (kind == ModuleKind.Ruleset)
        {
            Error(fx, "fx.module", "$", $"FX definitions are art, so they live in assets, extension or campaign modules; '{fx.Module}' is a {ModuleKinds.Name(kind)}.");
        }

        JsonElement json = fx.Json;
        if (json.TryGetProperty("duration", out JsonElement dur) && dur.GetDouble() <= 0)
        {
            Error(fx, "fx.duration", "$.duration", "duration must be a positive number of seconds.");
        }

        bool hasParticles = json.TryGetProperty("particles", out JsonElement particles) && particles.GetArrayLength() > 0;
        bool hasSprites = json.TryGetProperty("sprites", out JsonElement sprites) && sprites.GetArrayLength() > 0;
        bool hasLights = json.TryGetProperty("lights", out JsonElement lights) && lights.GetArrayLength() > 0;
        bool hasDecals = json.TryGetProperty("decals", out JsonElement decals) && decals.GetArrayLength() > 0;
        bool hasShader = json.TryGetProperty("shader", out JsonElement shader);
        bool hasSound = json.TryGetProperty("sound", out _);

        if (!hasParticles && !hasSprites && !hasLights && !hasDecals && !hasShader && !hasSound)
        {
            Error(fx, "fx.empty", "$", "An fx definition must declare at least one layer (particles, sprites, lights, decals, shader) or sound.");
        }

        if (hasParticles)
        {
            CheckFxParticles(fx, particles);
        }

        if (hasSprites)
        {
            CheckFxSprites(fx, sprites);
        }

        if (hasLights)
        {
            CheckFxLights(fx, lights);
        }

        if (hasDecals)
        {
            CheckFxDecals(fx, decals);
        }

        if (hasShader)
        {
            CheckFxShader(fx, shader);
        }
    }

    private void CheckFxParticles(Definition fx, JsonElement particles)
    {
        int index = 0;
        foreach (JsonElement emitter in particles.EnumerateArray())
        {
            string path = $"$.particles[{index++}]";
            if (_rules.References.TryGetValue((fx, $"{path}.sprite"), out Definition? sprite) && Media.MediaOf(sprite) == "video")
            {
                Error(fx, "fx.particles", $"{path}.sprite", $"{sprite.QualifiedId} is a video; particle sprites must be an image or sheet.");
            }

            if (emitter.TryGetProperty("frame_count", out JsonElement fc) && fc.GetInt32() < 1)
            {
                Error(fx, "fx.particles", $"{path}.frame_count", "frame_count must be at least 1.");
            }

            if (emitter.TryGetProperty("flipbook_fps", out JsonElement fps) && fps.GetDouble() < 0)
            {
                Error(fx, "fx.particles", $"{path}.flipbook_fps", "flipbook_fps must be 0 or greater.");
            }

            if (emitter.TryGetProperty("rate", out JsonElement rate) && rate.GetDouble() < 0)
            {
                Error(fx, "fx.particles", $"{path}.rate", "rate must be 0 or greater.");
            }

            if (emitter.TryGetProperty("burst", out JsonElement burst) && burst.GetInt32() < 0)
            {
                Error(fx, "fx.particles", $"{path}.burst", "burst must be 0 or greater.");
            }

            if (emitter.TryGetProperty("max_particles", out JsonElement maxP) && (maxP.GetInt32() < 1 || maxP.GetInt32() > 1024))
            {
                Error(fx, "fx.particles", $"{path}.max_particles", "max_particles must be from 1 to 1024.");
            }

            if (emitter.TryGetProperty("softness", out JsonElement soft) && soft.GetDouble() < 0)
            {
                Error(fx, "fx.particles", $"{path}.softness", "softness must be 0 or greater.");
            }

            if (emitter.TryGetProperty("lifetime", out JsonElement life))
            {
                double min = life[0].GetDouble();
                double max = life[1].GetDouble();
                if (min <= 0 || max < min)
                {
                    Error(fx, "fx.particles", $"{path}.lifetime", $"lifetime [{min}, {max}] must satisfy 0 < min <= max.");
                }
            }

            if (emitter.TryGetProperty("size_curve", out JsonElement sizeCurve))
            {
                if (sizeCurve.GetArrayLength() == 0)
                {
                    Error(fx, "fx.particles", $"{path}.size_curve", "size_curve must have at least one keyframe.");
                }

                double prevAge = -1;
                int k = 0;
                foreach (JsonElement key in sizeCurve.EnumerateArray())
                {
                    string kp = $"{path}.size_curve[{k++}]";
                    double age = key.GetProperty("age").GetDouble();
                    double val = key.GetProperty("value").GetDouble();
                    if (age < 0 || age > 1 || age < prevAge)
                    {
                        Error(fx, "fx.particles", $"{kp}.age", "age must lie in 0..1 in non-decreasing order.");
                    }

                    if (val < 0)
                    {
                        Error(fx, "fx.particles", $"{kp}.value", "size value must be 0 or greater.");
                    }

                    prevAge = age;
                }
            }

            if (emitter.TryGetProperty("color_curve", out JsonElement colorCurve))
            {
                if (colorCurve.GetArrayLength() == 0)
                {
                    Error(fx, "fx.particles", $"{path}.color_curve", "color_curve must have at least one keyframe.");
                }

                double prevAge = -1;
                int k = 0;
                foreach (JsonElement key in colorCurve.EnumerateArray())
                {
                    string kp = $"{path}.color_curve[{k++}]";
                    double age = key.GetProperty("age").GetDouble();
                    string color = key.GetProperty("color").GetString()!;
                    if (age < 0 || age > 1 || age < prevAge)
                    {
                        Error(fx, "fx.particles", $"{kp}.age", "age must lie in 0..1 in non-decreasing order.");
                    }

                    CheckFxHexColor(fx, "fx.color", $"{kp}.color", color);
                    prevAge = age;
                }
            }
        }
    }

    private void CheckFxSprites(Definition fx, JsonElement sprites)
    {
        int index = 0;
        foreach (JsonElement layer in sprites.EnumerateArray())
        {
            string path = $"$.sprites[{index++}]";
            if (_rules.References.TryGetValue((fx, $"{path}.asset"), out Definition? asset))
            {
                if (Media.MediaOf(asset) == "video")
                {
                    Error(fx, "fx.sprites", $"{path}.asset", $"{asset.QualifiedId} is a video; FX sprite layers require an image or sheet.");
                }
                else if (layer.TryGetProperty("animation", out JsonElement animEl))
                {
                    string anim = animEl.GetString()!;
                    if (Media.MediaOf(asset) != "sheet"
                        || !asset.Json.TryGetProperty("animations", out JsonElement anims)
                        || !anims.TryGetProperty(anim, out _))
                    {
                        Error(fx, "fx.sprites", $"{path}.animation", $"Asset '{asset.QualifiedId}' has no animation '{anim}'.");
                    }
                }
            }

            if (layer.TryGetProperty("height", out JsonElement h) && h.GetDouble() <= 0)
            {
                Error(fx, "fx.sprites", $"{path}.height", "height must be greater than 0.");
            }

            if (layer.TryGetProperty("softness", out JsonElement s) && s.GetDouble() < 0)
            {
                Error(fx, "fx.sprites", $"{path}.softness", "softness must be 0 or greater.");
            }

            if (layer.TryGetProperty("emission_intensity", out JsonElement ei) && ei.GetDouble() < 0)
            {
                Error(fx, "fx.sprites", $"{path}.emission_intensity", "emission_intensity must be 0 or greater.");
            }

            if (layer.TryGetProperty("wind_bend", out JsonElement wb) && wb.GetDouble() < 0)
            {
                Error(fx, "fx.sprites", $"{path}.wind_bend", "wind_bend must be 0 or greater.");
            }

            if (layer.TryGetProperty("tint", out JsonElement tint))
            {
                CheckFxHexColor(fx, "fx.color", $"{path}.tint", tint.GetString()!);
            }

            if (layer.TryGetProperty("emission_color", out JsonElement ec))
            {
                CheckFxHexColor(fx, "fx.color", $"{path}.emission_color", ec.GetString()!);
            }
        }
    }

    private void CheckFxLights(Definition fx, JsonElement lights)
    {
        int index = 0;
        foreach (JsonElement light in lights.EnumerateArray())
        {
            string path = $"$.lights[{index++}]";
            CheckFxHexColor(fx, "fx.color", $"{path}.color", light.GetProperty("color").GetString()!);
            if (light.TryGetProperty("intensity", out JsonElement intensity) && intensity.GetDouble() < 0)
            {
                Error(fx, "fx.lights", $"{path}.intensity", "intensity must be 0 or greater.");
            }

            if (light.TryGetProperty("range", out JsonElement range) && range.GetDouble() <= 0)
            {
                Error(fx, "fx.lights", $"{path}.range", "range must be greater than 0.");
            }

            if (light.TryGetProperty("flicker_speed", out JsonElement speed) && speed.GetDouble() < 0)
            {
                Error(fx, "fx.lights", $"{path}.flicker_speed", "flicker_speed must be 0 or greater.");
            }

            if (light.TryGetProperty("flicker_amount", out JsonElement amount) && (amount.GetDouble() < 0 || amount.GetDouble() > 1))
            {
                Error(fx, "fx.lights", $"{path}.flicker_amount", "flicker_amount must be between 0 and 1.");
            }
        }
    }

    private void CheckFxDecals(Definition fx, JsonElement decals)
    {
        List<Definition> images = DecalImages.OfFx(_rules, fx);
        if (images.Count > 1)
        {
            int second = Enumerable.Range(0, decals.GetArrayLength())
                .First(at => _rules.TryReference(fx, $"$.decals[{at}].asset") == images[1]);
            Error(fx, "fx.decals", $"$.decals[{second}].asset",
                $"{fx.QualifiedId}'s decals name {images.Count} images ({string.Join(", ", images.Select(image => image.QualifiedId))}), but {DecalImages.EngineLimit}. Give every decal of one fx the same image.");
        }

        int index = 0;
        foreach (JsonElement decal in decals.EnumerateArray())
        {
            string path = $"$.decals[{index++}]";
            if (_rules.References.TryGetValue((fx, $"{path}.asset"), out Definition? asset) && Media.MediaOf(asset) != "image")
            {
                Error(fx, "fx.decals", $"{path}.asset", $"{asset.QualifiedId} is a {Media.MediaOf(asset)}; decal assets must be an image.");
            }

            if (decal.TryGetProperty("size", out JsonElement size))
            {
                for (int axis = 0; axis < 3; axis++)
                {
                    if (size[axis].GetDouble() <= 0)
                    {
                        Error(fx, "fx.decals", $"{path}.size[{axis}]", "decal size components must be greater than 0.");
                    }
                }
            }

            if (decal.TryGetProperty("color", out JsonElement color))
            {
                CheckFxHexColor(fx, "fx.color", $"{path}.color", color.GetString()!);
            }

            if (decal.TryGetProperty("emission", out JsonElement emission))
            {
                CheckFxHexColor(fx, "fx.color", $"{path}.emission", emission.GetString()!);
            }

            if (decal.TryGetProperty("emission_intensity", out JsonElement ei) && ei.GetDouble() < 0)
            {
                Error(fx, "fx.decals", $"{path}.emission_intensity", "emission_intensity must be 0 or greater.");
            }
        }
    }

    private void CheckFxShader(Definition fx, JsonElement shader)
    {
        if (!_readFiles)
        {
            return;
        }

        string file = shader.GetProperty("file").GetString()!;
        ModuleSource source = _manifests[fx.Module].Source;
        if (file.Split('/').Any(part => part is "" or "." or "..") || file.Contains('\\', StringComparison.Ordinal) || file.Contains(':', StringComparison.Ordinal))
        {
            Error(fx, "fx.shader", "$.shader.file", $"'{file}' must be a relative path inside the module, with forward slashes.");
        }
        else if (InSource(file))
        {
            Error(fx, "fx.shader", "$.shader.file", SourceProblem(file));
        }
        else if (source.Excludes(file))
        {
            Error(fx, "fx.shader", "$.shader.file", ExcludedProblem(file));
        }
        else if (!file.EndsWith(".wgsl", StringComparison.OrdinalIgnoreCase))
        {
            Error(fx, "fx.shader", "$.shader.file", $"'{file}' must use the .wgsl extension.");
        }
        else if (!source.Contains(file))
        {
            Error(fx, "fx.shader", "$.shader.file", $"There is no shader file '{file}' in module '{fx.Module}' ({source.PathOf(file)}).");
        }
    }

    private void CheckAreaAtmosphere(Definition area) => CheckAtmosphere(area, "area.atmosphere");

    /// <summary>An area's own fx (and the campaign atmosphere fx it inherits) put down one decal image, until rusty-engine #11971.</summary>
    private void CheckAreaDecalImages(Definition area, Definition? campaign)
    {
        Definition? first = null;
        Definition? firstFx = null;
        foreach ((Definition fx, Definition owner, string path) in DecalImages.AuthoredFx(_rules, area, campaign))
        {
            Definition image = DecalImages.OfFx(_rules, fx)[0];
            if (first is null)
            {
                first = image;
                firstFx = fx;
            }
            else if (image != first)
            {
                Error(owner, "area.decals", path,
                    $"{area.QualifiedId} shows the decal images {first.QualifiedId} (from {firstFx!.QualifiedId}) and {image.QualifiedId} (from {fx.QualifiedId}), but {DecalImages.EngineLimit}. Use fx whose decals share one image in one area.");
                return;
            }
        }
    }

    private void CheckAtmosphere(Definition owner, string rule)
    {
        if (!owner.Json.TryGetProperty("atmosphere", out JsonElement atmo))
        {
            return;
        }

        if (atmo.TryGetProperty("fog", out JsonElement fog))
        {
            if (fog.TryGetProperty("color", out JsonElement color))
            {
                string raw = color.GetString()!;
                if (!string.Equals(raw.Trim(), "horizon", StringComparison.OrdinalIgnoreCase))
                {
                    CheckFxHexColor(owner, rule, "$.atmosphere.fog.color", raw);
                }
            }

            double start = fog.TryGetProperty("start", out JsonElement s) ? s.GetDouble() : 2.0;
            double end = fog.TryGetProperty("end", out JsonElement e) ? e.GetDouble() : 10.0;
            if (start < 0)
            {
                Error(owner, rule, "$.atmosphere.fog.start", "fog start must be 0 or greater.");
            }

            if (fog.GetProperty("mode").GetString() == "linear" && end <= start)
            {
                Error(owner, rule, "$.atmosphere.fog.end", $"linear fog end ({end}) must be greater than start ({start}).");
            }

            if (fog.TryGetProperty("density", out JsonElement d) && d.GetDouble() < 0)
            {
                Error(owner, rule, "$.atmosphere.fog.density", "fog density must be 0 or greater.");
            }
        }

        if (atmo.TryGetProperty("bloom", out JsonElement bloom))
        {
            if (bloom.TryGetProperty("threshold", out JsonElement t) && t.GetDouble() < 0)
            {
                Error(owner, rule, "$.atmosphere.bloom.threshold", "bloom threshold must be 0 or greater.");
            }

            if (bloom.TryGetProperty("intensity", out JsonElement i) && i.GetDouble() < 0)
            {
                Error(owner, rule, "$.atmosphere.bloom.intensity", "bloom intensity must be 0 or greater.");
            }
        }

        if (atmo.TryGetProperty("wind", out JsonElement wind))
        {
            if (wind.TryGetProperty("direction", out JsonElement dir)
                && dir[0].GetDouble() == 0
                && dir[1].GetDouble() == 0)
            {
                Error(owner, rule, "$.atmosphere.wind.direction", "wind direction must have non-zero length.");
            }

            if (wind.TryGetProperty("strength", out JsonElement s) && s.GetDouble() < 0)
            {
                Error(owner, rule, "$.atmosphere.wind.strength", "wind strength must be 0 or greater.");
            }

            if (wind.TryGetProperty("gust", out JsonElement g) && g.GetDouble() < 0)
            {
                Error(owner, rule, "$.atmosphere.wind.gust", "wind gust must be 0 or greater.");
            }
        }

        if (atmo.TryGetProperty("precipitation", out JsonElement precip))
        {
            if (precip.GetProperty("drops").GetInt32() < 0)
            {
                Error(owner, rule, "$.atmosphere.precipitation.drops", "precipitation drops must be 0 or greater.");
            }

            if (precip.TryGetProperty("size", out JsonElement sz) && sz.GetDouble() <= 0)
            {
                Error(owner, rule, "$.atmosphere.precipitation.size", "precipitation size must be greater than 0.");
            }

            if (precip.TryGetProperty("streak_seconds", out JsonElement st) && st.GetDouble() < 0)
            {
                Error(owner, rule, "$.atmosphere.precipitation.streak_seconds", "streak_seconds must be 0 or greater.");
            }

            if (precip.TryGetProperty("radius", out JsonElement rad) && rad.GetDouble() <= 0)
            {
                Error(owner, rule, "$.atmosphere.precipitation.radius", "precipitation radius must be greater than 0.");
            }

            if (precip.TryGetProperty("height", out JsonElement h) && h.GetDouble() <= 0)
            {
                Error(owner, rule, "$.atmosphere.precipitation.height", "precipitation height must be greater than 0.");
            }

            if (precip.TryGetProperty("pixel_size", out JsonElement px) && px.GetDouble() < 0)
            {
                Error(owner, rule, "$.atmosphere.precipitation.pixel_size", "pixel_size must be 0 or greater.");
            }

            if (precip.TryGetProperty("color", out JsonElement c))
            {
                CheckFxHexColor(owner, rule, "$.atmosphere.precipitation.color", c.GetString()!);
            }
        }
    }

    private void CheckFxHexColor(Definition def, string rule, string path, string value)
    {
        if (!FxHexColorPattern().IsMatch(value))
        {
            Error(def, rule, path, $"'{value}' is not a hex color; use #rgb, #rrggbb or #rrggbbaa.");
        }
    }

    [GeneratedRegex("^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex FxHexColorPattern();
}
