using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Grids;
using RustyTales.Sdk;

namespace RustyTales.Core.Generation;

public static partial class GenSteps
{
    private enum PortEdge
    {
        North,
        South,
        East,
        West,
    }

    private sealed record BlockPort(
        PortEdge Edge,
        int Offset,
        int Width,
        string Kind,
        string DoorMode,
        JsonElement? DoorFields);

    private sealed class BlockTemplate
    {
        public required IDefinition Fragment { get; init; }
        public required string Role { get; init; }
        public required long Weight { get; init; }
        public required int Min { get; init; }
        public required int? Max { get; init; }
        public required int MinDepth { get; init; }
        public required int? MaxDepth { get; init; }
        public required List<string> BaseRows { get; init; }
        public required List<BlockPort> BasePorts { get; init; }
        public required Dictionary<char, string> Legend { get; init; }
        public required Dictionary<char, string> Features { get; init; }
        public required Dictionary<char, JsonElement> CellFields { get; init; }
        public required List<(string Channel, Dictionary<char, long> Values)> Channels { get; init; }
        public required List<string> Tags { get; init; }
        public required bool SafeZone { get; init; }
        public required string? AmbientZone { get; init; }
        public int PlacedCount { get; set; }

        public bool IsCapOrBorder => Role is "cap" or "border";
        public bool IsGoalRole => Role is "exit" or "boss" or "objective" or "quest";
    }

    private sealed record OrientedBlock(
        BlockTemplate Template,
        int Turns,
        List<string> Rows,
        List<BlockPort> Ports)
    {
        public int Width => Rows[0].Length;
        public int Height => Rows.Count;
    }

    private sealed class PlacedBlock
    {
        public required int Index { get; init; }
        public required OrientedBlock Block { get; init; }
        public required int Left { get; init; }
        public required int Top { get; init; }
        public required int Region { get; init; }
        public required int Depth { get; init; }
        public required int? ParentIndex { get; init; }
        public required bool IsCap { get; init; }
        public HashSet<int> ConnectedPorts { get; } = [];
    }

    private sealed record PortConnection(
        PlacedBlock From,
        int FromPortIndex,
        PlacedBlock To,
        int ToPortIndex,
        bool IsTreeEdge);

    internal static void AssembleBlocks(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        string mode = run.Json.TryGetProperty("mode", out JsonElement modeEl) ? modeEl.GetString()! : "snap";
        bool rotate = run.Flag("rotate", true);
        bool connectLoops = run.Flag("connect_loops", true);
        bool markSafeStart = run.Flag("mark_safe_start", false);
        bool strict = run.Flag("strict", true);
        int margin = run.Json.TryGetProperty("margin", out JsonElement marginEl) ? Math.Max(0, marginEl.GetInt32()) : 1;
        long doorsChance = Fixed.From(run.Number("doors", 0.5m));
        JsonElement? doorFields = run.Json.TryGetProperty("door_fields", out JsonElement dfEl) ? dfEl : null;
        int lockedDoors = Math.Max(0, (int)decimal.Floor(run.Number("locked_doors", 0)));
        JsonElement? lockedDoorFields = run.Json.TryGetProperty("locked_door_fields", out JsonElement ldfEl) ? ldfEl : null;
        string? blockFeature = run.Json.TryGetProperty("block_feature", out JsonElement bfEl) ? bfEl.GetString() : null;
        GenTerrain wallTerrain = run.Json.TryGetProperty("wall", out _)
            ? run.Terrain("wall")
            : canvas.Terrains[0];
        GenTerrain? floorTerrain = run.Json.TryGetProperty("floor", out _)
            ? run.Terrain("floor")
            : canvas.Terrains.FirstOrDefault(t => !t.Solid);

        List<BlockTemplate> pool = ReadBlockTemplates(run);
        if (pool.Count == 0)
        {
            if (strict)
            {
                run.Fail($"assemble_blocks '{run.Json.GetProperty("id").GetString()}' has no fragments to place.");
            }

            return;
        }

        BlockTemplate? startTemplate = ResolveStartTemplate(run, pool);
        if (startTemplate is null)
        {
            if (strict)
            {
                run.Fail($"assemble_blocks '{run.Json.GetProperty("id").GetString()}' could not resolve a start fragment.");
            }

            return;
        }

        List<PlacedBlock> placed = [];
        List<PortConnection> connections = [];
        int[,] occupancy = new int[canvas.Width, canvas.Height];
        for (int y = 0; y < canvas.Height; y++)
        {
            for (int x = 0; x < canvas.Width; x++)
            {
                occupancy[x, y] = -1;
            }
        }

        if (mode == "grid")
        {
            AssembleGridMode(run, pool, startTemplate, rotate, connectLoops, margin, strict, placed, connections, occupancy);
        }
        else
        {
            AssembleSnapMode(run, pool, startTemplate, rotate, connectLoops, margin, strict, placed, connections, occupancy);
        }

        if (placed.Count == 0)
        {
            if (strict)
            {
                run.Fail($"assemble_blocks '{run.Json.GetProperty("id").GetString()}' failed to place the start block inside the {canvas.Width}x{canvas.Height} canvas.");
            }

            return;
        }

        // Check required minimum placements for non-cap pool entries.
        if (strict)
        {
            foreach (BlockTemplate tmpl in pool)
            {
                if (!tmpl.IsCapOrBorder && tmpl.Min > 0 && tmpl.PlacedCount < tmpl.Min)
                {
                    run.Fail($"assemble_blocks '{run.Json.GetProperty("id").GetString()}' placed {tmpl.PlacedCount} of required {tmpl.Min} '{tmpl.Fragment.QualifiedId}' ({tmpl.Role}).");
                    return;
                }
            }
        }

        // Stamp every placed block onto the canvas with its region, channels, tags, safe_zone, features, and optional block_feature.
        foreach (PlacedBlock pb in placed)
        {
            StampPlacedBlock(run, pb, markSafeStart && pb.Index == 0, blockFeature);
        }

        // Select progression chokepoint tree edges for locked_doors (deepest goal-role or deepest leaf branches).
        HashSet<int> lockedConnections = SelectLockedConnections(placed, connections, lockedDoors);

        // Apply every connected port pair's threshold edges (carving floor if needed and spanning full port width).
        for (int ci = 0; ci < connections.Count; ci++)
        {
            PortConnection conn = connections[ci];
            bool locked = lockedConnections.Contains(ci);
            ApplyPortConnection(run, conn, locked, doorsChance, doorFields, lockedDoorFields, floorTerrain);
        }

        // Seal any remaining unclosed ports so zero passages leak into adjacent blocks or void.
        SealUnconnectedPorts(canvas, placed, wallTerrain);
    }

    private static List<BlockTemplate> ReadBlockTemplates(GenLayer run)
    {
        JsonElement entries = run.Json.GetProperty("fragments");
        List<BlockTemplate> result = [];
        for (int i = 0; i < entries.GetArrayLength(); i++)
        {
            JsonElement entry = entries[i];
            IDefinition fragment = run.Reference($"{run.Path}.fragments[{i}].fragment");
            long weight = entry.TryGetProperty("weight", out _)
                ? Fixed.From(run.Value("weight", $"{run.Path}.fragments[{i}].weight").Number)
                : Fixed.One;
            string role = entry.TryGetProperty("role", out JsonElement roleEl)
                ? roleEl.GetString()!
                : (fragment.Json.TryGetProperty("role", out JsonElement fragRoleEl) ? fragRoleEl.GetString()! : "interior");
            int min = entry.TryGetProperty("min", out _)
                ? Math.Max(0, (int)decimal.Floor(run.Value("min", $"{run.Path}.fragments[{i}].min").Number))
                : 0;
            int? max = entry.TryGetProperty("max", out _)
                ? Math.Max(0, (int)decimal.Floor(run.Value("max", $"{run.Path}.fragments[{i}].max").Number))
                : null;
            int minDepth = entry.TryGetProperty("min_depth", out JsonElement mdEl) ? Math.Max(0, mdEl.GetInt32()) : 0;
            int? maxDepth = entry.TryGetProperty("max_depth", out JsonElement maxdEl) ? Math.Max(0, maxdEl.GetInt32()) : null;
            result.Add(BuildBlockTemplate(fragment, role, weight, min, max, minDepth, maxDepth));
        }

        return result;
    }

    private static BlockTemplate BuildBlockTemplate(
        IDefinition fragment,
        string role,
        long weight,
        int min,
        int? max,
        int minDepth,
        int? maxDepth)
    {
        List<string> rows = fragment.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetString()!).ToList();
        Dictionary<char, string> legend = fragment.Json.GetProperty("legend")
            .EnumerateObject()
            .ToDictionary(e => e.Name[0], e => e.Value.GetString()!);
        Dictionary<char, string> features = fragment.Json.TryGetProperty("features", out JsonElement featEl)
            ? featEl.EnumerateObject().ToDictionary(e => e.Name[0], e => e.Value.GetString()!)
            : [];
        Dictionary<char, JsonElement> cellFields = fragment.Json.TryGetProperty("cell_fields", out JsonElement cfEl)
            ? cfEl.EnumerateObject().ToDictionary(e => e.Name[0], e => e.Value.Clone())
            : [];
        List<(string Channel, Dictionary<char, long> Values)> channels = [];
        if (fragment.Json.TryGetProperty("channels", out JsonElement chEl))
        {
            foreach (JsonProperty ch in chEl.EnumerateObject())
            {
                Dictionary<char, long> map = [];
                foreach (JsonProperty gv in ch.Value.EnumerateObject())
                {
                    map[gv.Name[0]] = Fixed.From(gv.Value.GetDecimal());
                }

                channels.Add((ch.Name, map));
            }
        }

        List<string> tags = fragment.Json.TryGetProperty("tags", out JsonElement tagsEl)
            ? tagsEl.EnumerateArray().Select(t => t.GetString()!).ToList()
            : [];
        bool safeZone = fragment.Json.TryGetProperty("safe_zone", out JsonElement szEl) && szEl.ValueKind == JsonValueKind.True;
        string? ambientZone = fragment.Json.TryGetProperty("ambient_zone", out JsonElement azEl) && azEl.ValueKind == JsonValueKind.String
            ? azEl.GetString()
            : null;

        List<BlockPort> ports = [];
        if (fragment.Json.TryGetProperty("ports", out JsonElement portsEl))
        {
            foreach (JsonElement p in portsEl.EnumerateArray())
            {
                PortEdge edge = ParsePortEdge(p.GetProperty("edge").GetString()!);
                int offset = p.GetProperty("offset").GetInt32();
                int width = p.TryGetProperty("width", out JsonElement pwEl) ? Math.Max(1, pwEl.GetInt32()) : 1;
                string kind = p.TryGetProperty("kind", out JsonElement pkEl) && pkEl.ValueKind == JsonValueKind.String
                    ? pkEl.GetString()!
                    : "default";
                string doorMode = p.TryGetProperty("door", out JsonElement dmEl) && dmEl.ValueKind == JsonValueKind.String
                    ? dmEl.GetString()!
                    : "auto";
                JsonElement? pdf = p.TryGetProperty("door_fields", out JsonElement pdfEl) ? pdfEl.Clone() : null;
                ports.Add(new BlockPort(edge, offset, width, kind, doorMode, pdf));
            }
        }

        return new BlockTemplate
        {
            Fragment = fragment,
            Role = role,
            Weight = weight,
            Min = min,
            Max = max,
            MinDepth = minDepth,
            MaxDepth = maxDepth,
            BaseRows = rows,
            BasePorts = ports,
            Legend = legend,
            Features = features,
            CellFields = cellFields,
            Channels = channels,
            Tags = tags,
            SafeZone = safeZone,
            AmbientZone = ambientZone,
        };
    }

    private static BlockTemplate? ResolveStartTemplate(GenLayer run, List<BlockTemplate> pool)
    {
        if (run.Json.TryGetProperty("start", out _))
        {
            IDefinition startFrag = run.Reference($"{run.Path}.start");
            BlockTemplate? inPool = pool.FirstOrDefault(t => t.Fragment == startFrag);
            return inPool ?? BuildBlockTemplate(startFrag, "start", Fixed.One, 0, null, 0, null);
        }

        List<BlockTemplate> starts = pool.Where(t => t.Role == "start").ToList();
        if (starts.Count > 0)
        {
            return PickWeighted(run, starts, "start_pick");
        }

        return pool.FirstOrDefault(t => !t.IsCapOrBorder) ?? pool[0];
    }

    private static OrientedBlock Orient(BlockTemplate template, int turns)
    {
        int norm = ((turns % 4) + 4) % 4;
        List<string> rows = template.BaseRows;
        List<BlockPort> ports = template.BasePorts;
        for (int t = 0; t < norm; t++)
        {
            int curH = rows.Count;
            rows = TurnClockwise(rows);
            ports = ports.Select(p => RotatePortClockwise(p, curH)).ToList();
        }

        return new OrientedBlock(template, norm, rows, ports);
    }

    private static BlockPort RotatePortClockwise(BlockPort port, int beforeHeight) => port.Edge switch
    {
        PortEdge.North => port with { Edge = PortEdge.East },
        PortEdge.East => port with { Edge = PortEdge.South, Offset = beforeHeight - port.Offset - port.Width },
        PortEdge.South => port with { Edge = PortEdge.West },
        _ => port with { Edge = PortEdge.North, Offset = beforeHeight - port.Offset - port.Width },
    };

    private static PortEdge ParsePortEdge(string edge) => edge switch
    {
        "north" => PortEdge.North,
        "south" => PortEdge.South,
        "east" => PortEdge.East,
        _ => PortEdge.West,
    };

    private static PortEdge Opposite(PortEdge edge) => edge switch
    {
        PortEdge.North => PortEdge.South,
        PortEdge.South => PortEdge.North,
        PortEdge.East => PortEdge.West,
        _ => PortEdge.East,
    };

    private static bool PortsCompatible(BlockPort a, BlockPort b) =>
        a.Edge == Opposite(b.Edge)
        && a.Width == b.Width
        && (a.Kind == "*" || b.Kind == "*" || string.Equals(a.Kind, b.Kind, StringComparison.OrdinalIgnoreCase));

    private static (int Left, int Top) SnapPosition(PlacedBlock anchor, BlockPort anchorPort, OrientedBlock candidate, BlockPort candPort) => anchorPort.Edge switch
    {
        PortEdge.North => (anchor.Left + anchorPort.Offset - candPort.Offset, anchor.Top - candidate.Height),
        PortEdge.South => (anchor.Left + anchorPort.Offset - candPort.Offset, anchor.Top + anchor.Block.Height),
        PortEdge.East => (anchor.Left + anchor.Block.Width, anchor.Top + anchorPort.Offset - candPort.Offset),
        _ => (anchor.Left - candidate.Width, anchor.Top + anchorPort.Offset - candPort.Offset),
    };

    private static bool CanPlaceBlock(GenCanvas canvas, int[,] occupancy, OrientedBlock block, int left, int top, int margin)
    {
        if (left < margin || top < margin || left + block.Width > canvas.Width - margin || top + block.Height > canvas.Height - margin)
        {
            return false;
        }

        for (int y = 0; y < block.Height; y++)
        {
            for (int x = 0; x < block.Width; x++)
            {
                if (block.Rows[y][x] == ' ')
                {
                    continue;
                }

                int cx = left + x;
                int cy = top + y;
                if (occupancy[cx, cy] >= 0 || canvas.IsLocked(cx, cy))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static PlacedBlock RecordPlacedBlock(
        GenCanvas canvas,
        int[,] occupancy,
        List<PlacedBlock> placed,
        OrientedBlock block,
        int left,
        int top,
        int depth,
        int? parentIndex,
        bool isCap)
    {
        int index = placed.Count;
        int region = canvas.NewRegion();
        PlacedBlock pb = new()
        {
            Index = index,
            Block = block,
            Left = left,
            Top = top,
            Region = region,
            Depth = depth,
            ParentIndex = parentIndex,
            IsCap = isCap,
        };
        placed.Add(pb);
        block.Template.PlacedCount++;
        for (int y = 0; y < block.Height; y++)
        {
            for (int x = 0; x < block.Width; x++)
            {
                if (block.Rows[y][x] != ' ')
                {
                    occupancy[left + x, top + y] = index;
                }
            }
        }

        return pb;
    }

    private static void AssembleSnapMode(
        GenLayer run,
        List<BlockTemplate> pool,
        BlockTemplate startTemplate,
        bool rotate,
        bool connectLoops,
        int margin,
        bool strict,
        List<PlacedBlock> placed,
        List<PortConnection> connections,
        int[,] occupancy)
    {
        GenCanvas canvas = run.Canvas;
        int targetCount = Math.Max(1, (int)decimal.Floor(run.Number("count", 6)));
        int startTurns = rotate ? (int)run.Random.Draw("start_turn", 4) : 0;
        OrientedBlock startBlock = Orient(startTemplate, startTurns);

        int startLeft;
        int startTop;
        if (run.Json.TryGetProperty("origin", out JsonElement originEl))
        {
            startLeft = originEl[0].GetInt32();
            startTop = originEl[1].GetInt32();
        }
        else
        {
            startLeft = Math.Max(margin, (canvas.Width - startBlock.Width) / 2);
            startTop = Math.Max(margin, (canvas.Height - startBlock.Height) / 2);
        }

        if (!CanPlaceBlock(canvas, occupancy, startBlock, startLeft, startTop, margin))
        {
            return;
        }

        PlacedBlock root = RecordPlacedBlock(canvas, occupancy, placed, startBlock, startLeft, startTop, depth: 0, parentIndex: null, isCap: false);
        List<(PlacedBlock Block, int PortIndex)> frontier = [];
        for (int pi = 0; pi < root.Block.Ports.Count; pi++)
        {
            frontier.Add((root, pi));
        }

        List<BlockTemplate> interiorPool = pool.Where(t => !t.IsCapOrBorder && (t.Role != "start" || t.Max is > 1) && t.Weight > 0).ToList();
        List<BlockTemplate> capPool = pool.Where(t => t.IsCapOrBorder && t.Weight > 0).ToList();

        int nonCapCount = 1;
        int step = 0;
        while (frontier.Count > 0 && (nonCapCount < targetCount || interiorPool.Any(t => t.Min > t.PlacedCount)))
        {
            step++;
            if (step > Math.Max(64, targetCount * 16))
            {
                break;
            }

            // Prefer deeper frontier ports when placing required deep/objective/exit blocks; otherwise draw deterministically.
            List<BlockTemplate> unsatisfied = interiorPool
                .Where(t => t.Min > t.PlacedCount && (t.Max is null || t.PlacedCount < t.Max))
                .ToList();
            bool needDeepGoal = unsatisfied.Any(t => t.MinDepth > 0 || t.IsGoalRole) && nonCapCount >= Math.Max(1, targetCount - unsatisfied.Count);

            int frontierIdx = needDeepGoal
                ? Enumerable.Range(0, frontier.Count).OrderByDescending(i => frontier[i].Block.Depth).First()
                : (int)run.Random.Draw($"frontier.{step}", (uint)frontier.Count);

            (PlacedBlock anchor, int anchorPortIdx) = frontier[frontierIdx];
            frontier.RemoveAt(frontierIdx);
            if (anchor.ConnectedPorts.Contains(anchorPortIdx))
            {
                continue;
            }

            BlockPort anchorPort = anchor.Block.Ports[anchorPortIdx];
            int nextDepth = anchor.Depth + 1;

            // Gather all valid (template, orientation, candPortIdx, left, top) snaps.
            List<(OrientedBlock Block, int PortIdx, int Left, int Top, long Weight, bool Required)> candidates = [];
            IEnumerable<BlockTemplate> eligibleTemplates = interiorPool.Where(t =>
                (t.Max is null || t.PlacedCount < t.Max)
                && nextDepth >= t.MinDepth
                && (t.MaxDepth is null || nextDepth <= t.MaxDepth));

            // Once targetCount is reached, only place templates that still need to satisfy their min count.
            if (nonCapCount >= targetCount)
            {
                eligibleTemplates = eligibleTemplates.Where(t => t.Min > t.PlacedCount);
            }

            int[] rotations = rotate ? [0, 1, 2, 3] : [0];
            foreach (BlockTemplate tmpl in eligibleTemplates)
            {
                bool isRequired = tmpl.Min > tmpl.PlacedCount;
                foreach (int turns in rotations)
                {
                    OrientedBlock oriented = Orient(tmpl, turns);
                    for (int pi = 0; pi < oriented.Ports.Count; pi++)
                    {
                        BlockPort candPort = oriented.Ports[pi];
                        if (!PortsCompatible(anchorPort, candPort))
                        {
                            continue;
                        }

                        (int left, int top) = SnapPosition(anchor, anchorPort, oriented, candPort);
                        if (!CanPlaceBlock(canvas, occupancy, oriented, left, top, margin))
                        {
                            continue;
                        }

                        // Boost weight for required blocks when approaching targetCount or meeting their min_depth.
                        long w = tmpl.Weight;
                        if (isRequired && (nonCapCount >= Math.Max(1, targetCount - unsatisfied.Count) || nextDepth >= tmpl.MinDepth))
                        {
                            w = Math.Max(w, Fixed.One) * 8;
                        }

                        candidates.Add((oriented, pi, left, top, w, isRequired));
                    }
                }
            }

            if (candidates.Count == 0)
            {
                continue;
            }

            // If required blocks can fit right now and we're near the end of targetCount, restrict to required blocks!
            if (nonCapCount + unsatisfied.Count >= targetCount && candidates.Any(c => c.Required))
            {
                candidates = candidates.Where(c => c.Required).ToList();
            }

            long totalWeight = candidates.Sum(c => c.Weight);
            long draw = (long)run.Random.DrawWide($"snap.{step}", (ulong)Math.Max(1, totalWeight));
            var chosen = candidates.First(c => (draw -= c.Weight) < 0);

            PlacedBlock child = RecordPlacedBlock(canvas, occupancy, placed, chosen.Block, chosen.Left, chosen.Top, nextDepth, anchor.Index, isCap: false);
            nonCapCount++;
            anchor.ConnectedPorts.Add(anchorPortIdx);
            child.ConnectedPorts.Add(chosen.PortIdx);
            connections.Add(new PortConnection(anchor, anchorPortIdx, child, chosen.PortIdx, IsTreeEdge: true));

            if (connectLoops)
            {
                ConnectAdjacentMatchingPorts(placed, child, connections, occupancy);
            }

            for (int pi = 0; pi < child.Block.Ports.Count; pi++)
            {
                if (!child.ConnectedPorts.Contains(pi))
                {
                    frontier.Add((child, pi));
                }
            }
        }

        // Try snapping cap/border fragments onto any remaining open ports.
        if (capPool.Count > 0)
        {
            AttachCapsToOpenPorts(run, capPool, placed, connections, occupancy, rotate, margin);
        }

        _ = strict;
    }

    private static void AssembleGridMode(
        GenLayer run,
        List<BlockTemplate> pool,
        BlockTemplate startTemplate,
        bool rotate,
        bool connectLoops,
        int margin,
        bool strict,
        List<PlacedBlock> placed,
        List<PortConnection> connections,
        int[,] occupancy)
    {
        GenCanvas canvas = run.Canvas;
        int cols = Math.Max(1, (int)decimal.Floor(run.Number("cols", 3)));
        int rows = Math.Max(1, (int)decimal.Floor(run.Number("rows", 3)));
        int blockW = run.Json.TryGetProperty("block_size", out JsonElement bsEl) ? bsEl[0].GetInt32() : startTemplate.BaseRows[0].Length;
        int blockH = run.Json.TryGetProperty("block_size", out bsEl) ? bsEl[1].GetInt32() : startTemplate.BaseRows.Count;

        List<BlockTemplate> capPool = pool.Where(t => t.IsCapOrBorder && t.Weight > 0).ToList();
        List<BlockTemplate> interiorPool = pool.Where(t => !t.IsCapOrBorder && (t.Role != "start" || t.Max is > 1) && t.Weight > 0).ToList();

        int gridTotalW = cols * blockW;
        int gridTotalH = rows * blockH;
        int borderPadX = capPool.Count > 0 ? blockW : 0;
        int borderPadY = capPool.Count > 0 ? blockH : 0;

        int originX;
        int originY;
        if (run.Json.TryGetProperty("origin", out JsonElement originEl))
        {
            originX = originEl[0].GetInt32();
            originY = originEl[1].GetInt32();
        }
        else
        {
            originX = Math.Max(margin + borderPadX, (canvas.Width - gridTotalW) / 2);
            originY = Math.Max(margin + borderPadY, (canvas.Height - gridTotalH) / 2);
        }

        if (originX < margin || originY < margin || originX + gridTotalW > canvas.Width - margin || originY + gridTotalH > canvas.Height - margin)
        {
            if (strict)
            {
                run.Fail($"assemble_blocks grid ({cols}x{rows} blocks of {blockW}x{blockH}) does not fit in {canvas.Width}x{canvas.Height} canvas with margin {margin}.");
            }

            return;
        }

        PlacedBlock?[,] grid = new PlacedBlock?[cols, rows];
        int startGx = cols / 2;
        int startGy = rows / 2;

        // Place start block at (startGx, startGy).
        OrientedBlock startBlock = Orient(startTemplate, 0);
        if (startBlock.Width != blockW || startBlock.Height != blockH)
        {
            if (strict)
            {
                run.Fail($"Start fragment '{startTemplate.Fragment.QualifiedId}' ({startBlock.Width}x{startBlock.Height}) does not match grid block_size [{blockW}, {blockH}].");
            }

            return;
        }

        PlacedBlock root = RecordPlacedBlock(canvas, occupancy, placed, startBlock, originX + (startGx * blockW), originY + (startGy * blockH), depth: 0, parentIndex: null, isCap: false);
        grid[startGx, startGy] = root;

        // BFS outward across the cols × rows coarse block grid so every cell connects cleanly to its parent.
        Queue<(int Gx, int Gy)> queue = new();
        queue.Enqueue((startGx, startGy));
        (int Dx, int Dy, PortEdge FromEdge)[] dirs =
        [
            (0, -1, PortEdge.North),
            (1, 0, PortEdge.East),
            (0, 1, PortEdge.South),
            (-1, 0, PortEdge.West),
        ];

        int[] rotations = rotate ? [0, 1, 2, 3] : [0];
        int step = 0;
        while (queue.Count > 0)
        {
            (int gx, int gy) = queue.Dequeue();
            PlacedBlock parent = grid[gx, gy]!;

            // Shuffle neighbor direction order deterministically.
            List<(int Dx, int Dy, PortEdge FromEdge)> order = [.. dirs];
            for (int i = order.Count - 1; i > 0; i--)
            {
                int j = (int)run.Random.Draw($"gdir.{gx}.{gy}.{i}", (uint)(i + 1));
                (order[i], order[j]) = (order[j], order[i]);
            }

            foreach ((int dx, int dy, PortEdge fromEdge) in order)
            {
                int nx = gx + dx;
                int ny = gy + dy;
                if (nx < 0 || ny < 0 || nx >= cols || ny >= rows || grid[nx, ny] is not null)
                {
                    continue;
                }

                // Find port on parent facing fromEdge (if any).
                List<int> parentPortIndices = Enumerable.Range(0, parent.Block.Ports.Count)
                    .Where(pi => parent.Block.Ports[pi].Edge == fromEdge && !parent.ConnectedPorts.Contains(pi))
                    .ToList();
                if (parentPortIndices.Count == 0)
                {
                    continue;
                }

                step++;
                int nextDepth = parent.Depth + 1;
                int cellLeft = originX + (nx * blockW);
                int cellTop = originY + (ny * blockH);

                List<BlockTemplate> unsatisfied = interiorPool.Where(t => t.Min > t.PlacedCount && (t.Max is null || t.PlacedCount < t.Max)).ToList();
                int remainingSlots = (cols * rows) - placed.Count;

                List<(OrientedBlock Block, int ParentPortIdx, int ChildPortIdx, long Weight, bool Required)> candidates = [];
                foreach (BlockTemplate tmpl in interiorPool)
                {
                    if ((tmpl.Max is not null && tmpl.PlacedCount >= tmpl.Max)
                        || nextDepth < tmpl.MinDepth
                        || (tmpl.MaxDepth is not null && nextDepth > tmpl.MaxDepth))
                    {
                        continue;
                    }

                    bool isRequired = tmpl.Min > tmpl.PlacedCount;
                    foreach (int turns in rotations)
                    {
                        OrientedBlock oriented = Orient(tmpl, turns);
                        if (oriented.Width != blockW || oriented.Height != blockH)
                        {
                            continue;
                        }

                        if (!CanPlaceBlock(canvas, occupancy, oriented, cellLeft, cellTop, margin))
                        {
                            continue;
                        }

                        foreach (int pIdx in parentPortIndices)
                        {
                            BlockPort parentPort = parent.Block.Ports[pIdx];
                            for (int cIdx = 0; cIdx < oriented.Ports.Count; cIdx++)
                            {
                                BlockPort childPort = oriented.Ports[cIdx];
                                if (PortsCompatible(parentPort, childPort) && parentPort.Offset == childPort.Offset)
                                {
                                    long w = tmpl.Weight * (isRequired ? 6 : 1);
                                    candidates.Add((oriented, pIdx, cIdx, w, isRequired));
                                }
                            }
                        }
                    }
                }

                if (candidates.Count == 0)
                {
                    continue;
                }

                if (remainingSlots <= unsatisfied.Count && candidates.Any(c => c.Required))
                {
                    candidates = candidates.Where(c => c.Required).ToList();
                }

                long totalW = candidates.Sum(c => c.Weight);
                long draw = (long)run.Random.DrawWide($"gpick.{step}", (ulong)Math.Max(1, totalW));
                var chosen = candidates.First(c => (draw -= c.Weight) < 0);

                PlacedBlock child = RecordPlacedBlock(canvas, occupancy, placed, chosen.Block, cellLeft, cellTop, nextDepth, parent.Index, isCap: false);
                grid[nx, ny] = child;
                parent.ConnectedPorts.Add(chosen.ParentPortIdx);
                child.ConnectedPorts.Add(chosen.ChildPortIdx);
                connections.Add(new PortConnection(parent, chosen.ParentPortIdx, child, chosen.ChildPortIdx, IsTreeEdge: true));

                if (connectLoops)
                {
                    ConnectAdjacentMatchingPorts(placed, child, connections, occupancy);
                }

                queue.Enqueue((nx, ny));
            }
        }

        // Seal outward-facing perimeter ports with matching border/cap blocks when available.
        if (capPool.Count > 0)
        {
            AttachCapsToOpenPorts(run, capPool, placed, connections, occupancy, rotate, margin);
        }
    }

    private static void ConnectAdjacentMatchingPorts(
        List<PlacedBlock> placed,
        PlacedBlock newlyPlaced,
        List<PortConnection> connections,
        int[,] occupancy)
    {
        for (int pi = 0; pi < newlyPlaced.Block.Ports.Count; pi++)
        {
            if (newlyPlaced.ConnectedPorts.Contains(pi))
            {
                continue;
            }

            BlockPort port = newlyPlaced.Block.Ports[pi];
            (int ox, int oy) = PortOutwardCell(newlyPlaced, port, 0);
            if (ox < 0 || oy < 0 || ox >= occupancy.GetLength(0) || oy >= occupancy.GetLength(1))
            {
                continue;
            }

            int neighborIdx = occupancy[ox, oy];
            if (neighborIdx < 0 || neighborIdx == newlyPlaced.Index)
            {
                continue;
            }

            PlacedBlock neighbor = placed[neighborIdx];
            for (int npi = 0; npi < neighbor.Block.Ports.Count; npi++)
            {
                if (neighbor.ConnectedPorts.Contains(npi))
                {
                    continue;
                }

                BlockPort nPort = neighbor.Block.Ports[npi];
                if (!PortsCompatible(port, nPort))
                {
                    continue;
                }

                // Verify all cells of both ports align 1-to-1 across the shared boundary!
                bool aligned = true;
                for (int k = 0; k < port.Width; k++)
                {
                    (int aOutX, int aOutY) = PortOutwardCell(newlyPlaced, port, k);
                    (int bInX, int bInY) = PortInnerCell(neighbor, nPort, k);
                    if (aOutX != bInX || aOutY != bInY)
                    {
                        aligned = false;
                        break;
                    }
                }

                if (aligned)
                {
                    newlyPlaced.ConnectedPorts.Add(pi);
                    neighbor.ConnectedPorts.Add(npi);
                    connections.Add(new PortConnection(newlyPlaced, pi, neighbor, npi, IsTreeEdge: false));
                    break;
                }
            }
        }
    }

    private static void AttachCapsToOpenPorts(
        GenLayer run,
        List<BlockTemplate> capPool,
        List<PlacedBlock> placed,
        List<PortConnection> connections,
        int[,] occupancy,
        bool rotate,
        int margin)
    {
        GenCanvas canvas = run.Canvas;
        int[] rotations = rotate ? [0, 1, 2, 3] : [0];
        List<PlacedBlock> snapshot = [.. placed];
        int capStep = 0;
        foreach (PlacedBlock pb in snapshot)
        {
            for (int pi = 0; pi < pb.Block.Ports.Count; pi++)
            {
                if (pb.ConnectedPorts.Contains(pi))
                {
                    continue;
                }

                BlockPort openPort = pb.Block.Ports[pi];
                List<(OrientedBlock Block, int PortIdx, int Left, int Top, long Weight)> caps = [];
                foreach (BlockTemplate capTmpl in capPool)
                {
                    if (capTmpl.Max is not null && capTmpl.PlacedCount >= capTmpl.Max)
                    {
                        continue;
                    }

                    foreach (int turns in rotations)
                    {
                        OrientedBlock oriented = Orient(capTmpl, turns);
                        for (int cpi = 0; cpi < oriented.Ports.Count; cpi++)
                        {
                            BlockPort candPort = oriented.Ports[cpi];
                            if (!PortsCompatible(openPort, candPort))
                            {
                                continue;
                            }

                            (int left, int top) = SnapPosition(pb, openPort, oriented, candPort);
                            if (!CanPlaceBlock(canvas, occupancy, oriented, left, top, margin))
                            {
                                continue;
                            }

                            caps.Add((oriented, cpi, left, top, capTmpl.Weight));
                        }
                    }
                }

                if (caps.Count == 0)
                {
                    continue;
                }

                capStep++;
                long totalW = caps.Sum(c => c.Weight);
                long draw = (long)run.Random.DrawWide($"cap.{capStep}", (ulong)Math.Max(1, totalW));
                var chosen = caps.First(c => (draw -= c.Weight) < 0);
                PlacedBlock capBlock = RecordPlacedBlock(canvas, occupancy, placed, chosen.Block, chosen.Left, chosen.Top, pb.Depth + 1, pb.Index, isCap: true);
                pb.ConnectedPorts.Add(pi);
                capBlock.ConnectedPorts.Add(chosen.PortIdx);
                connections.Add(new PortConnection(pb, pi, capBlock, chosen.PortIdx, IsTreeEdge: true));
            }
        }
    }

    private static void StampPlacedBlock(GenLayer run, PlacedBlock pb, bool forceSafeZone, string? blockFeature)
    {
        GenCanvas canvas = run.Canvas;
        BlockTemplate tmpl = pb.Block.Template;
        List<string> rows = pb.Block.Rows;
        long depthVal = Fixed.From(pb.Depth);
        List<(int X, int Y)> passableCells = [];

        for (int y = 0; y < rows.Count; y++)
        {
            for (int x = 0; x < rows[y].Length; x++)
            {
                char glyph = rows[y][x];
                int cx = pb.Left + x;
                int cy = pb.Top + y;
                if (glyph == ' ' || !canvas.InBounds(cx, cy))
                {
                    continue;
                }

                GenTerrain terrain = run.TerrainNamed(tmpl.Legend[glyph]);
                canvas.SetTerrain(cx, cy, terrain);
                if (!terrain.Solid)
                {
                    canvas.SetRegion(cx, cy, pb.Region);
                    canvas.SetChannel("block_depth", cx, cy, depthVal);
                    if (tmpl.SafeZone || forceSafeZone)
                    {
                        canvas.SetChannel("safe_zone", cx, cy, Fixed.One);
                    }

                    foreach (string tag in tmpl.Tags)
                    {
                        canvas.SetChannel($"tag_{tag}", cx, cy, Fixed.One);
                    }

                    if (!string.IsNullOrWhiteSpace(tmpl.AmbientZone) && DefinitionIds.IsValid(tmpl.AmbientZone))
                    {
                        canvas.SetChannel($"ambient_{tmpl.AmbientZone}", cx, cy, Fixed.One);
                    }

                    passableCells.Add((cx, cy));
                }

                foreach ((string chName, Dictionary<char, long> chMap) in tmpl.Channels)
                {
                    if (chMap.TryGetValue(glyph, out long val))
                    {
                        canvas.SetChannel(chName, cx, cy, val);
                    }
                }

                if (tmpl.Features.TryGetValue(glyph, out string? feature))
                {
                    JsonElement? cellField = tmpl.CellFields.TryGetValue(glyph, out JsonElement cf) ? cf : null;
                    canvas.AddFeature(feature, cx, cy, cellField);
                }
            }
        }

        if (!pb.IsCap && !string.IsNullOrWhiteSpace(blockFeature) && passableCells.Count > 0)
        {
            (int bx, int by) = Centre(passableCells);
            canvas.AddFeature(blockFeature, bx, by);
        }
    }

    private static HashSet<int> SelectLockedConnections(List<PlacedBlock> placed, List<PortConnection> connections, int lockedDoors)
    {
        HashSet<int> locked = [];
        if (lockedDoors <= 0 || connections.Count == 0)
        {
            return locked;
        }

        // Only lock tree edges whose child subtree has no non-tree loop connection escaping back out!
        Dictionary<int, List<int>> children = [];
        foreach (PlacedBlock pb in placed)
        {
            if (pb.ParentIndex is int pIdx)
            {
                if (!children.TryGetValue(pIdx, out List<int>? list))
                {
                    list = [];
                    children[pIdx] = list;
                }

                list.Add(pb.Index);
            }
        }

        HashSet<int> SubtreeOf(int rootIdx)
        {
            HashSet<int> set = [rootIdx];
            Queue<int> q = new();
            q.Enqueue(rootIdx);
            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                if (children.TryGetValue(cur, out List<int>? ch))
                {
                    foreach (int c in ch)
                    {
                        if (set.Add(c))
                        {
                            q.Enqueue(c);
                        }
                    }
                }
            }

            return set;
        }

        List<(int ConnIdx, bool IsGoal, int Depth)> candidates = [];
        for (int i = 0; i < connections.Count; i++)
        {
            PortConnection conn = connections[i];
            if (!conn.IsTreeEdge || conn.To.IsCap)
            {
                continue;
            }

            HashSet<int> sub = SubtreeOf(conn.To.Index);
            bool hasLoopBypass = connections.Any(c =>
                !c.IsTreeEdge
                && (sub.Contains(c.From.Index) != sub.Contains(c.To.Index)));
            if (hasLoopBypass)
            {
                continue;
            }

            bool isGoal = sub.Any(idx => placed[idx].Block.Template.IsGoalRole);
            candidates.Add((i, isGoal, conn.To.Depth));
        }

        foreach (var cand in candidates
            .OrderByDescending(c => c.IsGoal)
            .ThenByDescending(c => c.Depth)
            .ThenBy(c => c.ConnIdx))
        {
            if (locked.Count >= lockedDoors)
            {
                break;
            }

            locked.Add(cand.ConnIdx);
        }

        return locked;
    }

    private static void ApplyPortConnection(
        GenLayer run,
        PortConnection conn,
        bool isLockedChokepoint,
        long doorsChance,
        JsonElement? defaultDoorFields,
        JsonElement? lockedDoorFields,
        GenTerrain? floorTerrain)
    {
        GenCanvas canvas = run.Canvas;
        BlockPort portA = conn.From.Block.Ports[conn.FromPortIndex];
        BlockPort portB = conn.To.Block.Ports[conn.ToPortIndex];

        GenEdge edgeKind;
        JsonElement? edgeFields = null;

        if (isLockedChokepoint)
        {
            edgeKind = GenEdge.Door;
            edgeFields = lockedDoorFields ?? portB.DoorFields ?? portA.DoorFields ?? defaultDoorFields;
        }
        else
        {
            string explicitMode = portA.DoorMode != "auto" ? portA.DoorMode : portB.DoorMode;
            JsonElement? portFields = portA.DoorFields ?? portB.DoorFields ?? defaultDoorFields;
            switch (explicitMode)
            {
                case "open":
                    edgeKind = GenEdge.Open;
                    break;
                case "secret":
                    edgeKind = GenEdge.Secret;
                    break;
                case "locked":
                    edgeKind = GenEdge.Door;
                    edgeFields = portFields ?? lockedDoorFields;
                    break;
                case "door":
                    edgeKind = GenEdge.Door;
                    edgeFields = portFields;
                    break;
                default:
                    bool makeDoor = run.Random.Draw($"pdoor.{conn.From.Index}.{conn.FromPortIndex}.{conn.To.Index}.{conn.ToPortIndex}", (uint)Fixed.One) < doorsChance;
                    edgeKind = makeDoor ? GenEdge.Door : GenEdge.Open;
                    edgeFields = makeDoor ? portFields : null;
                    break;
            }
        }

        for (int k = 0; k < portA.Width; k++)
        {
            (int ax, int ay) = PortInnerCell(conn.From, portA, k);
            (int bx, int by) = PortInnerCell(conn.To, portB, k);
            if (!canvas.InBounds(ax, ay) || !canvas.InBounds(bx, by))
            {
                continue;
            }

            // Ensure both sides of the port threshold are passable floor cells belonging to their blocks' regions.
            if (canvas.TerrainAt(ax, ay).Solid && floorTerrain is not null)
            {
                canvas.SetTerrain(ax, ay, floorTerrain);
                canvas.SetRegion(ax, ay, conn.From.Region);
            }

            if (canvas.TerrainAt(bx, by).Solid && floorTerrain is not null)
            {
                canvas.SetTerrain(bx, by, floorTerrain);
                canvas.SetRegion(bx, by, conn.To.Region);
            }

            if (canvas.Passable(ax, ay) && canvas.Passable(bx, by))
            {
                canvas.MarkEdge(ax, ay, bx, by, edgeKind, edgeKind == GenEdge.Door ? edgeFields : null);
            }
        }
    }

    private static void SealUnconnectedPorts(GenCanvas canvas, List<PlacedBlock> placed, GenTerrain wallTerrain)
    {
        foreach (PlacedBlock pb in placed)
        {
            for (int pi = 0; pi < pb.Block.Ports.Count; pi++)
            {
                if (pb.ConnectedPorts.Contains(pi))
                {
                    continue;
                }

                BlockPort port = pb.Block.Ports[pi];
                for (int k = 0; k < port.Width; k++)
                {
                    (int ax, int ay) = PortInnerCell(pb, port, k);
                    (int ox, int oy) = PortOutwardCell(pb, port, k);
                    if (!canvas.InBounds(ax, ay))
                    {
                        continue;
                    }

                    // If the outer neighbor is passable (another block we didn't connect to), explicitly mark a solid wall edge.
                    if (canvas.InBounds(ox, oy) && canvas.Passable(ax, ay) && canvas.Passable(ox, oy))
                    {
                        canvas.MarkEdge(ax, ay, ox, oy, GenEdge.Wall);
                    }
                    else if (canvas.InBounds(ox, oy) && !canvas.Passable(ox, oy))
                    {
                        // Outer neighbor is already solid: ensure wall terrain holds cleanly and edge stays sealed.
                        if (!canvas.IsLocked(ox, oy) && canvas.TerrainAt(ox, oy).Solid == false)
                        {
                            canvas.SetTerrain(ox, oy, wallTerrain);
                        }
                    }
                }
            }
        }
    }

    private static (int X, int Y) PortInnerCell(PlacedBlock pb, BlockPort port, int k) => port.Edge switch
    {
        PortEdge.North => (pb.Left + port.Offset + k, pb.Top),
        PortEdge.South => (pb.Left + port.Offset + k, pb.Top + pb.Block.Height - 1),
        PortEdge.East => (pb.Left + pb.Block.Width - 1, pb.Top + port.Offset + k),
        _ => (pb.Left, pb.Top + port.Offset + k),
    };

    private static (int X, int Y) PortOutwardCell(PlacedBlock pb, BlockPort port, int k) => port.Edge switch
    {
        PortEdge.North => (pb.Left + port.Offset + k, pb.Top - 1),
        PortEdge.South => (pb.Left + port.Offset + k, pb.Top + pb.Block.Height),
        PortEdge.East => (pb.Left + pb.Block.Width, pb.Top + port.Offset + k),
        _ => (pb.Left - 1, pb.Top + port.Offset + k),
    };

    private static BlockTemplate PickWeighted(GenLayer run, List<BlockTemplate> list, string key)
    {
        long total = list.Sum(t => Math.Max(1, t.Weight));
        long draw = (long)run.Random.DrawWide(key, (ulong)total);
        return list.First(t => (draw -= Math.Max(1, t.Weight)) < 0);
    }
}
