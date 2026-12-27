using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Flows;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// What an area's voxels are of, by material slot, in the one table that fire, blasts, heat, shocks, sounds and falling pieces
/// go by. The slot's surface says so in the area's <c>surface_set</c>: the floor's on a floor, the ceiling's over a room, and
/// on all else that of its sides.
/// </summary>
/// <param name="slots">The area's slots, numbered from 1 as they come into use.</param>
/// <param name="breakable">Whether its voxels can go, but for floors and ceilings, which never do. What burns out there stays as it is.</param>
/// <param name="burns">Whether there is fire in the area. Without it, nothing turns to char.</param>
internal sealed class VoxelMatters(Definition surfaceSet, Dictionary<VoxelBlock, uint> slots, Func<VoxelBlock, uint> slotOf, bool breakable, bool burns)
{
    private const float PascalsPerKilopascal = 1000f;
    private const float WattsPerKilowatt = 1000f;

    /// <summary>
    /// Grams of dust a cubic metre of a broken wall leaves in the air: a haze round the hole for some seconds. A real one
    /// leaves thousands of times that, in which nobody sees their hand. What conducts is metal and leaves none.
    /// </summary>
    private const float Dust = 3f;

    /// <summary>What flies of metal: dark bits, and no dust.</summary>
    private static readonly BlastSplinters Shards = BlastSplinters.Masonry with { Colour = new Color(0.2f, 0.2f, 0.22f, 1), Dust = null };

    private readonly MatterTable _table = new();
    private uint _known;

    /// <summary>How many slots it knows, for whoever has told the Engine of fewer.</summary>
    public uint Count => _known;

    /// <summary>All of them as the Engine takes them, with every slot in use by now: a body is weighed once, as it is bound.</summary>
    public MatterTable Table
    {
        get
        {
            Follow();
            return _table;
        }
    }

    /// <summary>What a slot is of.</summary>
    public Matter this[uint slot] => Table[slot];

    /// <summary>The surface that says what a block is of.</summary>
    public static string SurfaceOf(VoxelBlock block) => block.Top ?? block.Bottom ?? block.Sides;

    /// <summary>Kilograms in a cubic metre of a slot.</summary>
    public float DensityOf(uint slot) => this[slot].Weighs!.Value;

    /// <summary>Takes in the slots that came into use since, and those their voxels turn to.</summary>
    public void Follow()
    {
        JsonElement surfaces = surfaceSet.Json.GetProperty("surfaces");
        while (_known < slots.Count)
        {
            uint slot = _known + 1;
            VoxelBlock block = slots.First(entry => entry.Value == slot).Key;
            JsonElement surface = surfaces.GetProperty(SurfaceOf(block));
            SurfaceMatter says = SurfaceMatter.Of(surface);
            SurfaceSounds? sounds = SurfaceSounds.Of(surface);
            float density = surfaces.GetProperty(block.Sides).TryGetProperty("density", out JsonElement weighs) ? weighs.GetSingle() : VoxelDomain.DefaultDensity;

            // The Engine takes away at once what it breaks, so a floor it thought weak would take the front with it.
            // Breakable .cubeobject bodies stay breakable/burnable even in intact (breakable: false) terrain areas,
            // while intact (breakable: false) bodies never break or burn even in breakable terrain areas (#12802).
            bool goes = block.Kind switch
            {
                VoxelBlockKind.BreakableBody => true,
                VoxelBlockKind.IntactBody => false,
                _ => breakable && block is { Top: null, Bottom: null },
            };
            _table[slot] = Like(says.Burns?.Like, sounds?.Like) with
            {
                Burns = burns && block.Kind != VoxelBlockKind.IntactBody && says.Burns is SurfaceBurns fire ? FireOf(fire, goes, SlotLike) : default,
                Breaks = goes && says.Stands is double stands ? new BlastMatter(0, (float)stands * PascalsPerKilopascal, density, says.Conducts ? 0 : Dust / density) : default,
                Weighs = density,
                Sounds = sounds is null ? null : SurfaceImpacts.Sounding(sounds),
                Conducts = says.Conducts,
            };
            _known = slot;

            uint SlotLike(string surface) => slotOf(new VoxelBlock(surface, block.Top is null ? null : surface, block.Bottom is null ? null : surface, block.Kind));
        }
    }

    /// <summary>What a matter is that burns or sounds like something: how it takes up warmth, and what flies of it as it breaks.</summary>
    private static Matter Like(string? burning, string? sounding) => burning switch
    {
        "timber" => Matters.Boards(0),
        "char" => Matters.Char,
        "cloth" => Matters.Cloth,
        "thatch" => Matters.Thatch,
        "glass" => Matters.Glass,
        _ => sounding switch
        {
            "wood" => Matters.Boards(0),
            "brick" => Matters.Brick,
            "glass" => Matters.Glass,
            "metal" => Matters.Iron with { Splinters = Shards },
            "earth" => Matters.Earth,
            _ => Matters.Stone,
        },
    };

    /// <summary>Timber is as char is until it chars, which the surface says itself.</summary>
    private static FireMatter FireOf(SurfaceBurns burns, bool goes, Func<string, uint> slotOf)
    {
        FireMatter like = burns.Like switch
        {
            "cloth" => FireMatters.Cloth(0),
            "thatch" => FireMatters.Thatch(0),
            "oil" => FireMatters.Oil(0),
            "glass" => FireMatters.Glass(0),
            _ => FireMatters.Char(0),
        };
        return like with
        {
            Seconds = (float?)burns.Seconds ?? like.Seconds,
            Ignites = (float?)burns.Catches ?? like.Ignites,
            Power = (float?)burns.Heat * WattsPerKilowatt ?? like.Power,
            Smoke = (float?)burns.Smoke ?? like.Smoke,
            Chars = burns.Chars is not null,
            CharSlot = burns.Chars is string charred ? slotOf(charred) : 0,
            Remains = burns.Leaves is not null ? FireRemains.Slot : goes ? FireRemains.Nothing : FireRemains.Same,
            RemainsSlot = burns.Leaves is string left ? slotOf(left) : 0,
        };
    }
}
