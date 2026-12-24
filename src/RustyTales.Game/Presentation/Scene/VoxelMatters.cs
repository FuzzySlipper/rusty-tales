using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// What an area's voxels are of, by material slot: how they burn, what blast they stand and whether a current runs through
/// them. The slot's surface says so in the area's <c>surface_set</c>: the floor's on a floor, the ceiling's over a room, and
/// on all else that of its sides.
/// </summary>
/// <param name="slots">The area's slots, numbered from 1 as they come into use.</param>
/// <param name="densityOf">Kilograms in a cubic metre of a slot.</param>
/// <param name="breakable">Whether its voxels can go, but for floors and ceilings, which never do. What burns out there stays as it is.</param>
internal sealed class VoxelMatters(Definition surfaceSet, Dictionary<VoxelBlock, uint> slots, Func<VoxelBlock, uint> slotOf, Func<uint, float> densityOf, bool breakable)
{
    private const float PascalsPerKilopascal = 1000f;
    private const float WattsPerKilowatt = 1000f;

    /// <summary>
    /// Grams of dust a cubic metre of a broken wall leaves in the air: a haze round the hole for some seconds. A real one
    /// leaves thousands of times that, in which nobody sees their hand. What conducts is metal and leaves none.
    /// </summary>
    private const float Dust = 3f;

    private uint _known;

    /// <summary>How each slot that burns does, in the order they came into use.</summary>
    public List<FireMatter> Fires { get; } = [];

    /// <summary>What each slot that a blast can break stands, in the order they came into use.</summary>
    public List<BlastMatter> Blasts { get; } = [];

    public List<uint> Conducting { get; } = [];

    /// <summary>The surface that says what a block is of.</summary>
    public static string SurfaceOf(VoxelBlock block) => block.Top ?? block.Bottom ?? block.Sides;

    /// <summary>Takes in the slots that came into use since, and those their voxels turn to.</summary>
    public void Follow()
    {
        JsonElement surfaces = surfaceSet.Json.GetProperty("surfaces");
        while (_known < slots.Count)
        {
            uint slot = ++_known;
            VoxelBlock block = slots.First(entry => entry.Value == slot).Key;
            SurfaceMatter matter = SurfaceMatter.Of(surfaces.GetProperty(SurfaceOf(block)));

            // The Engine takes away at once what it breaks, so a floor it thought weak would take the front with it.
            bool goes = breakable && block is { Top: null, Bottom: null };
            if (matter.Conducts)
            {
                Conducting.Add(slot);
            }

            if (goes && matter.Stands is double stands)
            {
                Blasts.Add(new BlastMatter(slot, (float)stands * PascalsPerKilopascal, densityOf(slot), matter.Conducts ? 0 : Dust / densityOf(slot)));
            }

            if (matter.Burns is SurfaceBurns burns)
            {
                Fires.Add(FireOf(slot, burns, goes, SlotLike));
            }

            uint SlotLike(string surface) => slotOf(new VoxelBlock(surface, block.Top is null ? null : surface, block.Bottom is null ? null : surface));
        }
    }

    /// <summary>Timber is as char is until it chars, which the surface says itself.</summary>
    private static FireMatter FireOf(uint slot, SurfaceBurns burns, bool goes, Func<string, uint> slotOf)
    {
        FireMatter like = burns.Like switch
        {
            "cloth" => FireMatters.Cloth(slot),
            "thatch" => FireMatters.Thatch(slot),
            "oil" => FireMatters.Oil(slot),
            _ => FireMatters.Char(slot),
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
