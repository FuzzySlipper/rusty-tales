using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Generation;
using RustyTales.Sdk;

namespace Volley.Native.Procgen;

/// <summary>
/// <c>volley_trenches</c>: digs a trench line across the field every
/// <c>spacing</c> rows, leaving <c>gaps</c> crossings in each, placed from the
/// layer's seeded random scope so the field stays crossable and a seed always
/// digs the same lines.
/// </summary>
public static class TrenchStep
{
    public static DefinitionType Shape { get; } = new(
        "volley_trenches",
        "Digs trench lines across the field every `spacing` rows, each with `gaps` seeded crossings.",
        [
            new("terrain", new TextKind(), true, "The terrain a trench is dug as, one the generator declares."),
            new("spacing", new IntegerKind(), false, "Rows from one trench line to the next, 2 or more; 3 without it."),
            new("gaps", new IntegerKind(), false, "Crossings left open in each line, 1 or more; 1 without it."),
        ],
        """{ "id": "lines", "step": "volley_trenches", "terrain": "trench", "spacing": 3, "gaps": 1 }""");

    public static void Run(GenLayer layer)
    {
        GenTerrain trench = layer.Terrain("terrain");
        int spacing = Math.Max(2, layer.Integer("spacing", 3));
        int gaps = Math.Max(1, layer.Integer("gaps", 1));
        GenCanvas canvas = layer.Canvas;
        for (int y = spacing; y < canvas.Height - 1; y += spacing)
        {
            HashSet<int> open = [];
            for (int gap = 0; gap < gaps; gap++)
            {
                open.Add(1 + (int)layer.Random.Draw($"row{y}.gap{gap}", (uint)Math.Max(1, canvas.Width - 2)));
            }

            for (int x = 1; x < canvas.Width - 1; x++)
            {
                if (!open.Contains(x) && !canvas.IsLocked(x, y) && layer.Where(x, y))
                {
                    canvas.SetTerrain(x, y, trench);
                }
            }
        }
    }
}
