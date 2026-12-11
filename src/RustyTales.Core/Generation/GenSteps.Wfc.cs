using System.Globalization;
using System.Text.Json;
using RustyTales.Kernel.Generation;
using RustyTales.Sdk;

namespace RustyTales.Core.Generation;

public static partial class GenSteps
{
    // East, south, west, north: direction d's opposite is (d + 2) % 4.
    private static readonly int[] StepX = [1, 0, -1, 0];
    private static readonly int[] StepY = [0, 1, 0, -1];
    private static readonly string[] DirectionNames = ["east", "south", "west", "north"];

    /// <summary>
    /// Wave function collapse, the simple tiled model, with the generator's
    /// terrains as tiles. Every cell the layer fills starts with each tile its
    /// weights allow; the cells it keeps narrow their neighbours; then, until
    /// every cell holds one tile, the cell with the fewest left takes one drawn
    /// by weight and the choice narrows the cells around it. A cell left with
    /// none is a contradiction, and the layer starts again from the same start
    /// with the next try's draws. The canvas changes only when a try succeeds.
    /// </summary>
    internal static void Wfc(GenLayer run)
    {
        GenCanvas canvas = run.Canvas;
        WfcRules rules = WfcRules.Read(run);
        List<(int X, int Y)> cells = Cells(run, null).Where(cell => !canvas.IsLocked(cell.X, cell.Y)).ToList();
        if (cells.Count == 0)
        {
            return;
        }

        string layer = run.Text("id");
        WfcGrid start = WfcGrid.Start(run, rules, cells);
        if (start.Empty() is int unweighted)
        {
            run.Fail($"Layer '{layer}' can't fill ({unweighted % canvas.Width}, {unweighted / canvas.Width}): its weights give every tile 0 or less there. Give a tile weight there, or keep \"where\" off that cell.");
            return;
        }

        if (start.Propagate(start.Seeded()) is int blocked)
        {
            run.Fail($"Layer '{layer}' can't fill ({blocked % canvas.Width}, {blocked / canvas.Width}){start.Around(blocked)}: no tile its rules and weights allow fits there, before any draw, so no try can change that. Allow the pairs it needs in \"example\" or \"neighbours\", give a tile weight there, or keep \"where\" off that cell.");
            return;
        }

        int tries = run.Integer("tries", 10);
        int stuck = -1;
        for (int attempt = 0; attempt < tries; attempt++)
        {
            WfcGrid grid = start.Copy();
            if (grid.Collapse(run.Random.Child($"try.{attempt}")) is int contradiction)
            {
                stuck = contradiction;
                continue;
            }

            foreach ((int x, int y) in cells)
            {
                canvas.SetTerrain(x, y, rules.Tiles[grid.Decided((y * canvas.Width) + x)]);
            }

            return;
        }

        run.Fail($"Layer '{layer}' hit a contradiction in each of its {tries} {(tries == 1 ? "try" : "tries")}; the last left ({stuck % canvas.Width}, {stuck / canvas.Width}) no tile. Allow more pairs in \"example\" or \"neighbours\", or raise \"tries\".");
    }

    /// <summary>A wfc layer's tiles (in the generator's terrain order), the pairs allowed in each direction, and the tiles' default weights.</summary>
    private sealed class WfcRules
    {
        private readonly bool[] _allowed;

        private WfcRules(List<GenTerrain> tiles, bool[] allowed, long[] weights)
        {
            Tiles = tiles;
            _allowed = allowed;
            Weights = weights;
        }

        public List<GenTerrain> Tiles { get; }

        /// <summary>Each tile's weight without a "weights" entry: its count in the example, or 1.</summary>
        public long[] Weights { get; }

        /// <summary>The tile index of a terrain, or -1 when it isn't one of the layer's tiles.</summary>
        public int IndexOf(GenTerrain terrain) => Tiles.FindIndex(tile => tile.Index == terrain.Index);

        /// <summary>Whether tile <paramref name="b"/> may sit one step in <paramref name="direction"/> from tile <paramref name="a"/>.</summary>
        public bool Allows(int direction, int a, int b) => _allowed[(((direction * Tiles.Count) + a) * Tiles.Count) + b];

        public static WfcRules Read(GenLayer run)
        {
            IReadOnlyList<GenTerrain> terrains = run.Canvas.Terrains;
            List<(int A, int B, int Direction)> pairs = [];
            Dictionary<int, long> counts = [];
            if (run.Json.TryGetProperty("example", out JsonElement example))
            {
                List<string> rows = example.EnumerateArray().Select(row => row.GetString()!).ToList();
                int?[][] grid = rows.Select(row => row.Select(glyph => glyph == ' ' ? null : (int?)terrains.First(terrain => terrain.Glyph == glyph).Index).ToArray()).ToArray();
                for (int y = 0; y < grid.Length; y++)
                {
                    for (int x = 0; x < grid[y].Length; x++)
                    {
                        if (grid[y][x] is not int a)
                        {
                            continue;
                        }

                        counts[a] = counts.GetValueOrDefault(a) + 1;
                        if (x + 1 < grid[y].Length && grid[y][x + 1] is int east)
                        {
                            pairs.Add((a, east, 0));
                        }

                        if (y + 1 < grid.Length && grid[y + 1][x] is int south)
                        {
                            pairs.Add((a, south, 1));
                        }
                    }
                }
            }

            if (run.Json.TryGetProperty("neighbours", out JsonElement neighbours))
            {
                foreach (JsonProperty entry in neighbours.EnumerateObject())
                {
                    int a = run.TerrainNamed(entry.Name).Index;
                    foreach (JsonElement other in entry.Value.EnumerateArray())
                    {
                        int b = run.TerrainNamed(other.GetString()!).Index;
                        for (int direction = 0; direction < 2; direction++)
                        {
                            pairs.Add((a, b, direction));
                            pairs.Add((b, a, direction));
                        }
                    }
                }
            }

            HashSet<int> used = pairs.SelectMany(pair => new[] { pair.A, pair.B }).Concat(counts.Keys).ToHashSet();
            List<GenTerrain> tiles = terrains.Where(terrain => used.Contains(terrain.Index)).ToList();
            Dictionary<int, int> index = tiles.Select((tile, at) => (tile.Index, at)).ToDictionary(entry => entry.Index, entry => entry.at);
            int count = tiles.Count;
            bool[] allowed = new bool[4 * count * count];
            foreach ((int a, int b, int direction) in pairs)
            {
                // A pair learned one way round also holds the other: b west of a when a is east of b.
                allowed[(((direction * count) + index[a]) * count) + index[b]] = true;
                allowed[((((direction + 2) * count) + index[b]) * count) + index[a]] = true;
            }

            long[] weights = tiles.Select(tile => Fixed.FromInt(counts.GetValueOrDefault(tile.Index, 1))).ToArray();
            return new WfcRules(tiles, allowed, weights);
        }
    }

    /// <summary>
    /// The tiles still possible on every cell of the canvas. Cells the layer
    /// fills are free; a kept cell holding one of the tiles has just that one,
    /// and a kept cell holding another terrain has none and narrows nothing.
    /// </summary>
    private sealed class WfcGrid
    {
        private readonly int _width;
        private readonly int _height;
        private readonly WfcRules _rules;
        private readonly bool[] _free;
        private readonly bool[] _possible;
        private readonly int[] _options;
        private readonly long[] _weights;

        private WfcGrid(int width, int height, WfcRules rules, bool[] free, bool[] possible, int[] options, long[] weights)
        {
            _width = width;
            _height = height;
            _rules = rules;
            _free = free;
            _possible = possible;
            _options = options;
            _weights = weights;
        }

        private int TileCount => _rules.Tiles.Count;

        public static WfcGrid Start(GenLayer run, WfcRules rules, List<(int X, int Y)> cells)
        {
            GenCanvas canvas = run.Canvas;
            int size = canvas.Width * canvas.Height;
            int count = rules.Tiles.Count;
            bool[] free = new bool[size];
            bool[] possible = new bool[size * count];
            int[] options = new int[size];
            long[] weights = new long[size * count];
            for (int y = 0; y < canvas.Height; y++)
            {
                for (int x = 0; x < canvas.Width; x++)
                {
                    int kept = rules.IndexOf(canvas.TerrainAt(x, y));
                    if (kept >= 0)
                    {
                        possible[(((y * canvas.Width) + x) * count) + kept] = true;
                        options[(y * canvas.Width) + x] = 1;
                    }
                }
            }

            Dictionary<int, string> weighed = [];
            if (run.Json.TryGetProperty("weights", out JsonElement given))
            {
                foreach (JsonProperty entry in given.EnumerateObject())
                {
                    weighed[rules.IndexOf(run.TerrainNamed(entry.Name))] = $"weights.{entry.Name}";
                }
            }

            foreach ((int x, int y) in cells)
            {
                int cell = (y * canvas.Width) + x;
                free[cell] = true;
                options[cell] = 0;
                for (int tile = 0; tile < count; tile++)
                {
                    long weight = weighed.TryGetValue(tile, out string? field)
                        ? Fixed.From(run.ValueAt(field, x, y).Number)
                        : rules.Weights[tile];
                    weights[(cell * count) + tile] = Math.Max(weight, 0);
                    possible[(cell * count) + tile] = weight > 0;
                    options[cell] += weight > 0 ? 1 : 0;
                }
            }

            return new WfcGrid(canvas.Width, canvas.Height, rules, free, possible, options, weights);
        }

        public WfcGrid Copy() => new(_width, _height, _rules, _free, (bool[])_possible.Clone(), (int[])_options.Clone(), _weights);

        /// <summary>A free cell whose weights leave it no tile, if any.</summary>
        public int? Empty()
        {
            for (int cell = 0; cell < _free.Length; cell++)
            {
                if (_free[cell] && _options[cell] == 0)
                {
                    return cell;
                }
            }

            return null;
        }

        /// <summary>Every cell holding a tile or more, to narrow their neighbours from.</summary>
        public Queue<int> Seeded() => new(Enumerable.Range(0, _width * _height).Where(cell => _options[cell] > 0));

        /// <summary>The one tile a decided cell holds.</summary>
        public int Decided(int cell) => Enumerable.Range(0, TileCount).First(tile => _possible[(cell * TileCount) + tile]);

        /// <summary>
        /// Decides cells until every free cell holds one tile, drawing from
        /// <paramref name="random"/>: null when it finishes, else the cell a
        /// contradiction left empty.
        /// </summary>
        public int? Collapse(GenRandom random)
        {
            for (int step = 0; ; step++)
            {
                int least = int.MaxValue;
                List<int> tied = [];
                for (int cell = 0; cell < _free.Length; cell++)
                {
                    if (!_free[cell] || _options[cell] < 2 || _options[cell] > least)
                    {
                        continue;
                    }

                    if (_options[cell] < least)
                    {
                        least = _options[cell];
                        tied.Clear();
                    }

                    tied.Add(cell);
                }

                if (tied.Count == 0)
                {
                    return null;
                }

                string at = step.ToString(CultureInfo.InvariantCulture);
                int chosen = tied.Count == 1 ? tied[0] : tied[(int)random.Draw($"cell.{at}", (uint)tied.Count)];
                int offset = chosen * TileCount;
                long total = 0;
                for (int tile = 0; tile < TileCount; tile++)
                {
                    total += _possible[offset + tile] ? _weights[offset + tile] : 0;
                }

                long draw = (long)random.DrawWide($"tile.{at}", (ulong)total);
                for (int tile = 0; tile < TileCount; tile++)
                {
                    bool keep = false;
                    if (_possible[offset + tile])
                    {
                        draw -= _weights[offset + tile];
                        keep = draw < 0 && draw + _weights[offset + tile] >= 0;
                    }

                    _possible[offset + tile] = keep;
                }

                _options[chosen] = 1;
                if (Propagate(new Queue<int>([chosen])) is int contradiction)
                {
                    return contradiction;
                }
            }
        }

        /// <summary>
        /// Narrows the free cells next to each queued cell to the tiles some
        /// tile of it allows, queueing every cell that narrowed: null when all
        /// are consistent, else the first cell left with no tile.
        /// </summary>
        public int? Propagate(Queue<int> queue)
        {
            while (queue.TryDequeue(out int cell))
            {
                int x = cell % _width;
                int y = cell / _width;
                for (int direction = 0; direction < 4; direction++)
                {
                    int nx = x + StepX[direction];
                    int ny = y + StepY[direction];
                    if (nx < 0 || ny < 0 || nx >= _width || ny >= _height)
                    {
                        continue;
                    }

                    int next = (ny * _width) + nx;
                    if (!_free[next] || !Narrow(cell, direction, next))
                    {
                        continue;
                    }

                    if (_options[next] == 0)
                    {
                        return next;
                    }

                    queue.Enqueue(next);
                }
            }

            return null;
        }

        /// <summary>The kept cells next to <paramref name="cell"/> that narrow it, for a message: " (beside the pine to the north)".</summary>
        public string Around(int cell)
        {
            int x = cell % _width;
            int y = cell / _width;
            List<string> beside = [];
            for (int direction = 0; direction < 4; direction++)
            {
                int nx = x + StepX[direction];
                int ny = y + StepY[direction];
                int next = (ny * _width) + nx;
                if (nx >= 0 && ny >= 0 && nx < _width && ny < _height && !_free[next] && _options[next] == 1)
                {
                    beside.Add($"the {_rules.Tiles[Decided(next)].Name} to the {DirectionNames[direction]}");
                }
            }

            return beside.Count == 0 ? "" : $" (beside {string.Join(" and ", beside)})";
        }

        /// <summary>Drops the tiles of <paramref name="next"/> that no tile of <paramref name="cell"/> allows there; true when any went.</summary>
        private bool Narrow(int cell, int direction, int next)
        {
            bool narrowed = false;
            for (int b = 0; b < TileCount; b++)
            {
                if (!_possible[(next * TileCount) + b])
                {
                    continue;
                }

                bool supported = false;
                for (int a = 0; a < TileCount && !supported; a++)
                {
                    supported = _possible[(cell * TileCount) + a] && _rules.Allows(direction, a, b);
                }

                if (!supported)
                {
                    _possible[(next * TileCount) + b] = false;
                    _options[next]--;
                    narrowed = true;
                }
            }

            return narrowed;
        }
    }
}
