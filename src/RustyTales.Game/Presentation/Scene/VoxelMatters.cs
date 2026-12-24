using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// What an area's voxels are of, by material slot: how they burn, what blast they stand and whether a current runs through
/// them. The surface on a slot's sides says so in the area's <c>surface_set</c>.
/// </summary>
/// <param name="slots">The area's slots, numbered from 1 as they come into use.</param>
/// <param name="densityOf">Kilograms in a cubic metre of a slot.</param>
/// <param name="breakable">Whether its voxels can go. Where they can't, what burns out stays as it is.</param>
internal sealed class VoxelMatters(Definition surfaceSet, Dictionary<VoxelBlock, uint> slots, Func<string, uint> slotOf, Func<uint, float> densityOf, bool breakable)
{
    private const float PascalsPerKilopascal = 1000f;
    private const float WattsPerKilowatt = 1000f;

    /// <summary>Grams of dust a kilogram of a broken wall leaves in the air: boards 8, brick 25.</summary>
    private const float Dust = 12f;

    private uint _known;

    /// <summary>How each slot that burns does, in the order they came into use.</summary>
    public List<FireMatter> Fires { get; } = [];

    /// <summary>What each slot that a blast can break stands, in the order they came into use.</summary>
    public List<BlastMatter> Blasts { get; } = [];

    public List<uint> Conducting { get; } = [];

    /// <summary>Takes in the slots that came into use since, and those their voxels turn to.</summary>
    public void Follow()
    {
        JsonElement surfaces = surfaceSet.Json.GetProperty("surfaces");
        while (_known < slots.Count)
        {
            uint slot = ++_known;
            SurfaceMatter matter = SurfaceMatter.Of(surfaces.GetProperty(slots.First(entry => entry.Value == slot).Key.Sides));
            if (matter.Conducts)
            {
                Conducting.Add(slot);
            }

            if (breakable && matter.Stands is double stands)
            {
                Blasts.Add(new BlastMatter(slot, (float)stands * PascalsPerKilopascal, densityOf(slot), Dust));
            }

            if (matter.Burns is SurfaceBurns burns)
            {
                Fires.Add(FireOf(slot, burns));
            }
        }
    }

    /// <summary>Timber is as char is until it chars, which the surface says itself.</summary>
    private FireMatter FireOf(uint slot, SurfaceBurns burns)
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
            Remains = burns.Leaves is not null ? FireRemains.Slot : breakable ? FireRemains.Nothing : FireRemains.Same,
            RemainsSlot = burns.Leaves is string left ? slotOf(left) : 0,
        };
    }
}
