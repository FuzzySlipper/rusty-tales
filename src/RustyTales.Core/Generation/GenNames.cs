using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Generation;

/// <summary>
/// What a generator's rules may name: its terrains, the channels its layers
/// write and its parameters. Checks gen.&lt;field&gt; and cell.&lt;field&gt; reads
/// when the module loads.
/// </summary>
public sealed record GenNames(IReadOnlySet<string> Terrains, IReadOnlySet<string> Channels, IReadOnlySet<string> Params)
{
    public static GenNames None { get; } = new(new HashSet<string>(), new HashSet<string>(), new HashSet<string>());

    public static GenNames Of(Definition generator, RuleSet? rules = null)
    {
        HashSet<string> terrains = new(StringComparer.Ordinal);
        if (generator.Json.TryGetProperty("terrain", out JsonElement terrain) && terrain.ValueKind == JsonValueKind.Object)
        {
            terrains.UnionWith(terrain.EnumerateObject().Select(entry => entry.Name));
        }

        HashSet<string> channels = new(StringComparer.Ordinal);
        if (generator.Json.TryGetProperty("layers", out JsonElement layers) && layers.ValueKind == JsonValueKind.Array)
        {
            int layerIdx = 0;
            foreach (JsonElement layer in layers.EnumerateArray())
            {
                string layerPath = $"$.layers[{layerIdx++}]";
                if (layer.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (layer.TryGetProperty("channel", out JsonElement channel)
                    && channel.ValueKind == JsonValueKind.String)
                {
                    channels.Add(channel.GetString()!);
                }

                string? step = layer.TryGetProperty("step", out JsonElement stepEl) && stepEl.ValueKind == JsonValueKind.String
                    ? stepEl.GetString()
                    : null;
                if (step == "mark_path" && !layer.TryGetProperty("channel", out _))
                {
                    channels.Add("main_path");
                }
                else if (step is "assemble_blocks" or "stamp")
                {
                    if (step == "assemble_blocks")
                    {
                        channels.Add("block_depth");
                        channels.Add("safe_zone");
                    }

                    if (rules is not null)
                    {
                        void HarvestFragment(string refPath)
                        {
                            if (!rules.References.TryGetValue((generator, refPath), out Definition? frag))
                            {
                                return;
                            }

                            if (frag.Json.TryGetProperty("safe_zone", out JsonElement szEl) && szEl.ValueKind == JsonValueKind.True)
                            {
                                channels.Add("safe_zone");
                            }

                            if (frag.Json.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (JsonElement t in tagsEl.EnumerateArray())
                                {
                                    if (t.ValueKind == JsonValueKind.String)
                                    {
                                        channels.Add($"tag_{t.GetString()!}");
                                    }
                                }
                            }

                            if (frag.Json.TryGetProperty("ambient_zone", out JsonElement azEl)
                                && azEl.ValueKind == JsonValueKind.String
                                && !string.IsNullOrWhiteSpace(azEl.GetString()))
                            {
                                channels.Add($"ambient_{azEl.GetString()!}");
                            }

                            if (frag.Json.TryGetProperty("channels", out JsonElement chEl) && chEl.ValueKind == JsonValueKind.Object)
                            {
                                foreach (JsonProperty ch in chEl.EnumerateObject())
                                {
                                    channels.Add(ch.Name);
                                }
                            }
                        }

                        if (layer.TryGetProperty("start", out _))
                        {
                            HarvestFragment($"{layerPath}.start");
                        }

                        if (layer.TryGetProperty("fragments", out JsonElement fragsEl) && fragsEl.ValueKind == JsonValueKind.Array)
                        {
                            for (int fi = 0; fi < fragsEl.GetArrayLength(); fi++)
                            {
                                HarvestFragment($"{layerPath}.fragments[{fi}].fragment");
                            }
                        }
                    }
                }
            }
        }

        HashSet<string> parameters = new(StringComparer.Ordinal);
        if (generator.Json.TryGetProperty("params", out JsonElement declared) && declared.ValueKind == JsonValueKind.Object)
        {
            parameters.UnionWith(declared.EnumerateObject().Select(entry => entry.Name));
        }

        return new GenNames(terrains, channels, parameters);
    }

    public ExprType CheckGen(PathExpr path)
    {
        if (path.Key is null)
        {
            return path.Name switch
            {
                "width" or "height" or "regions" or "doors" or "locked_doors" or "one_way_doors" or "secret_doors" or "attempt" => ExprType.Number,
                _ => throw new ExpressionException($"'gen.{path.Name}' is not something a generator gives. Read gen.width, gen.height, gen.regions, gen.doors, gen.locked_doors, gen.one_way_doors, gen.secret_doors, gen.attempt, gen.param.<name>, gen.count.<feature> or gen.cells.<terrain>.", path.Column),
            };
        }

        switch (path.Name)
        {
            case "param":
                Known(Params, path.Key, "parameter", "Declare it in the generator's \"params\".", path.Column);
                return ExprType.Number;
            case "count":
                Feature(path.Key, path.Column);
                return ExprType.Number;
            case "spent":
                Feature(path.Key, path.Column);
                return ExprType.Number;
            case "cells":
                Known(Terrains, path.Key, "terrain", "Declare it in the generator's \"terrain\".", path.Column);
                return ExprType.Number;
            default:
                throw new ExpressionException($"'gen.{path.Name}.{path.Key}' is not something a generator gives. Read gen.param.<name>, gen.count.<feature>, gen.spent.<layer> or gen.cells.<terrain>.", path.Column);
        }
    }

    public ExprType CheckCell(PathExpr path)
    {
        if (path.Key is null)
        {
            return path.Name switch
            {
                "x" or "y" or "region" or "region_size" or "border" or "sightline" => ExprType.Number,
                "terrain" or "feature" => ExprType.Text,
                "locked" => ExprType.Boolean,
                _ => throw new ExpressionException($"'cell.{path.Name}' is not something a canvas cell gives. Read cell.x, cell.y, cell.terrain, cell.feature, cell.region, cell.region_size, cell.border, cell.locked, cell.sightline, cell.is.<terrain>, cell.near.<terrain>, cell.value.<channel>, cell.distance.<feature> or cell.los.<feature>.", path.Column),
            };
        }

        switch (path.Name)
        {
            case "is":
                Known(Terrains, path.Key, "terrain", "Declare it in the generator's \"terrain\".", path.Column);
                return ExprType.Boolean;
            case "near":
                Known(Terrains, path.Key, "terrain", "Declare it in the generator's \"terrain\".", path.Column);
                return ExprType.Number;
            case "value":
                Known(Channels, path.Key, "channel", "A noise layer writes it with \"channel\".", path.Column);
                return ExprType.Number;
            case "distance":
            case "distance_unlocked":
            case "reachable":
            case "los":
                Feature(path.Key, path.Column);
                return ExprType.Number;
            default:
                throw new ExpressionException($"'cell.{path.Name}.{path.Key}' is not something a canvas cell gives. Read cell.is.<terrain>, cell.near.<terrain>, cell.value.<channel>, cell.distance.<feature>, cell.distance_unlocked.<feature>, cell.reachable.<feature> or cell.los.<feature>.", path.Column);
        }
    }

    private static void Known(IReadOnlySet<string> names, string name, string what, string fix, int column)
    {
        if (!names.Contains(name))
        {
            string known = names.Count == 0 ? $"This generator has no {what}s." : $"Its {what}s: {string.Join(", ", names.Order(StringComparer.Ordinal))}.";
            throw new ExpressionException($"'{name}' is not a {what} of this generator. {known} {fix}", column);
        }
    }

    private static void Feature(string name, int column)
    {
        if (!DefinitionIds.IsValid(name))
        {
            throw new ExpressionException($"'{name}' is not a valid feature name. Use {DefinitionIds.FormatDescription}.", column);
        }
    }
}
