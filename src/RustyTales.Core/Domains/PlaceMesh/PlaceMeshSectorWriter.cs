using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Domains;

/// <summary>An area's place mesh cut into sectors: the files to write into the module (its manifest last) and what they hold.</summary>
public sealed record CompiledPlaceMeshSectors(
    string Manifest,
    int GridX,
    int GridY,
    int Sectors,
    int MeshSectors,
    int CellSectors,
    long MeshBytes,
    IReadOnlyList<(string Path, byte[] Bytes)> Files);

/// <summary>Writes the sector files <see cref="PlaceMeshSectors"/> reads, for <c>tales place-mesh compile --sector-size</c>.</summary>
public static class PlaceMeshSectorWriter
{
    /// <param name="directory">The module-relative folder the files go in; empty for the module's root.</param>
    public static CompiledPlaceMeshSectors Compile(
        RuleSet rules,
        Definition area,
        string directory,
        int sectorSize,
        int activeRadius,
        int hysteresisRadius)
    {
        List<(string Path, byte[] Bytes)> files = [];
        CompiledPlaceMesh compiled = CompiledPlaceMesh.Build(area, rules);
        (int worldW, int worldH) = ResolveAreaWorldExtent(area, compiled);
        int gridX = Math.Max(1, (worldW + sectorSize - 1) / sectorSize);
        int gridY = Math.Max(1, (worldH + sectorSize - 1) / sectorSize);

        Dictionary<(int Sx, int Sy), List<CompiledPlaceMeshPart>> partsBySector = [];
        foreach (CompiledPlaceMeshPart part in compiled.Parts)
        {
            if (part.Positions.Length == 0 || part.Indices.Length == 0)
            {
                continue;
            }

            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
            foreach (System.Numerics.Vector3 v in part.Positions)
            {
                minX = Math.Min(minX, v.X);
                maxX = Math.Max(maxX, v.X);
                minZ = Math.Min(minZ, v.Z);
                maxZ = Math.Max(maxZ, v.Z);
            }

            double cx = (minX + maxX) * 0.5;
            double cz = (minZ + maxZ) * 0.5;
            int sx = Math.Clamp((int)Math.Floor(cx / sectorSize), 0, gridX - 1);
            int sy = Math.Clamp((int)Math.Floor(cz / sectorSize), 0, gridY - 1);
            if (!partsBySector.TryGetValue((sx, sy), out List<CompiledPlaceMeshPart>? list))
            {
                list = [];
                partsBySector[(sx, sy)] = list;
            }

            list.Add(part);
        }

        Dictionary<(int Sx, int Sy), List<JsonNode>> cellsBySector = [];
        if (area.Json.TryGetProperty("cells", out JsonElement cellsEl) && cellsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement cell in cellsEl.EnumerateArray())
            {
                if (!cell.TryGetProperty("prefab", out _) || !cell.TryGetProperty("at", out JsonElement atEl) || atEl.GetArrayLength() < 2)
                {
                    continue;
                }

                int sx = Math.Clamp(atEl[0].GetInt32() / sectorSize, 0, gridX - 1);
                int sy = Math.Clamp(atEl[1].GetInt32() / sectorSize, 0, gridY - 1);
                if (!cellsBySector.TryGetValue((sx, sy), out List<JsonNode>? cList))
                {
                    cList = [];
                    cellsBySector[(sx, sy)] = cList;
                }

                cList.Add(JsonNode.Parse(cell.GetRawText())!);
            }
        }

        Dictionary<(int Sx, int Sy), int> actorsBySector = [];
        if (area.Json.TryGetProperty("characters", out JsonElement actorsEl) && actorsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement actor in actorsEl.EnumerateArray())
            {
                if (!actor.TryGetProperty("position", out JsonElement position) || !position.TryGetProperty("at", out JsonElement atEl) || atEl.GetArrayLength() < 2)
                {
                    continue;
                }

                int sx = Math.Clamp(atEl[0].GetInt32() / sectorSize, 0, gridX - 1);
                int sy = Math.Clamp(atEl[1].GetInt32() / sectorSize, 0, gridY - 1);
                actorsBySector[(sx, sy)] = actorsBySector.GetValueOrDefault((sx, sy)) + 1;
            }
        }

        JsonArray manifestSectors = [];
        long totalPrMeshBytes = 0;
        int meshSectors = 0;
        int cellSectors = 0;

        for (int sx = 0; sx < gridX; sx++)
        {
            for (int sy = 0; sy < gridY; sy++)
            {
                partsBySector.TryGetValue((sx, sy), out List<CompiledPlaceMeshPart>? sParts);
                cellsBySector.TryGetValue((sx, sy), out List<JsonNode>? sCells);
                int actorCount = actorsBySector.GetValueOrDefault((sx, sy));

                string? prmeshRel = null;
                long prmeshBytesLen = 0;
                string? cutawaysRel = null;
                string? cellsRel = null;
                int partCount = 0;
                int roofCount = 0;

                if (sParts is { Count: > 0 })
                {
                    PackedPlaceMeshBinary packed = compiled.PackSubsetToBinary(sParts);
                    byte[] binBytes = packed.Binary.Write();
                    prmeshRel = string.IsNullOrEmpty(directory) ? $"s_{sx}_{sy}.prmesh" : $"{directory}/s_{sx}_{sy}.prmesh";
                    prmeshBytesLen = binBytes.Length;
                    partCount = packed.Binary.Parts.Count;
                    totalPrMeshBytes += prmeshBytesLen;
                    meshSectors++;

                    files.Add((prmeshRel, binBytes));

                    if (packed.Cutaways.Count > 0)
                    {
                        roofCount = packed.Cutaways.Select(c => c.RoofId).Distinct(StringComparer.Ordinal).Count();
                        cutawaysRel = string.IsNullOrEmpty(directory) ? $"s_{sx}_{sy}.cutaways.json" : $"{directory}/s_{sx}_{sy}.cutaways.json";
                        JsonArray cutArr = [];
                        foreach (PlaceBinaryCutawayDef c in packed.Cutaways)
                        {
                            JsonObject cutObj = new()
                            {
                                ["part_index"] = c.PartIndex,
                                ["roof"] = c.RoofId,
                                ["role"] = c.Role,
                            };
                            if (c.Story is int st)
                            {
                                cutObj["story"] = st;
                            }

                            if (c.Facing is Facing fac)
                            {
                                cutObj["facing"] = Facings.Name(fac);
                            }

                            if (c.Solid is bool sol)
                            {
                                cutObj["solid"] = sol;
                            }

                            cutArr.Add(cutObj);
                        }

                        files.Add((cutawaysRel, Encoding.UTF8.GetBytes(cutArr.ToJsonString())));
                    }
                }

                if (sCells is { Count: > 0 })
                {
                    cellsRel = string.IsNullOrEmpty(directory) ? $"s_{sx}_{sy}.cells.json" : $"{directory}/s_{sx}_{sy}.cells.json";
                    cellSectors++;
                    files.Add((cellsRel, Encoding.UTF8.GetBytes(new JsonArray(sCells.ToArray()).ToJsonString())));
                }

                if (prmeshRel is null && cellsRel is null && actorCount == 0)
                {
                    continue;
                }

                manifestSectors.Add(new JsonObject
                {
                    ["sx"] = sx,
                    ["sy"] = sy,
                    ["bounds"] = new JsonArray(sx * sectorSize, sy * sectorSize, Math.Min(worldW, (sx + 1) * sectorSize), Math.Min(worldH, (sy + 1) * sectorSize)),
                    ["prmesh"] = prmeshRel,
                    ["prmesh_bytes"] = prmeshBytesLen,
                    ["cutaways"] = cutawaysRel,
                    ["cells"] = cellsRel,
                    ["parts"] = partCount,
                    ["props"] = sCells?.Count ?? 0,
                    ["roofs"] = roofCount,
                    ["actors"] = actorCount,
                });
            }
        }

        string manifestRel = string.IsNullOrEmpty(directory) ? "manifest.json" : $"{directory}/manifest.json";
        JsonObject manifestJson = new()
        {
            ["schema"] = PlaceMeshSectors.CurrentSchema,
            ["sector_size"] = sectorSize,
            ["active_radius"] = activeRadius,
            ["hysteresis_radius"] = hysteresisRadius,
            ["world_size"] = new JsonArray(worldW, worldH),
            ["grid"] = new JsonArray(gridX, gridY),
            ["total_prmesh_bytes"] = totalPrMeshBytes,
            ["sectors"] = manifestSectors,
        };

        files.Add((manifestRel, Encoding.UTF8.GetBytes(manifestJson.ToJsonString(new JsonSerializerOptions { WriteIndented = true }))));

        return new CompiledPlaceMeshSectors(manifestRel, gridX, gridY, manifestSectors.Count, meshSectors, cellSectors, totalPrMeshBytes, files);
    }

    private static (int Width, int Height) ResolveAreaWorldExtent(Definition area, CompiledPlaceMesh compiled)
    {
        if (area.Json.TryGetProperty("terrain", out JsonElement terr)
            && terr.TryGetProperty("size", out JsonElement tSize)
            && tSize.ValueKind == JsonValueKind.Array
            && tSize.GetArrayLength() >= 2)
        {
            return (Math.Max(1, tSize[0].GetInt32()), Math.Max(1, tSize[1].GetInt32()));
        }

        if (area.Json.TryGetProperty("continuous", out JsonElement cont)
            && cont.TryGetProperty("bounds", out JsonElement bounds)
            && bounds.TryGetProperty("max", out JsonElement bMax)
            && bMax.ValueKind == JsonValueKind.Array
            && bMax.GetArrayLength() >= 2)
        {
            return (Math.Max(1, (int)Math.Ceiling(bMax[0].GetDouble())), Math.Max(1, (int)Math.Ceiling(bMax[1].GetDouble())));
        }

        return (Math.Max(1, (int)Math.Ceiling(compiled.BoundsMax.X)), Math.Max(1, (int)Math.Ceiling(compiled.BoundsMax.Y)));
    }
}
