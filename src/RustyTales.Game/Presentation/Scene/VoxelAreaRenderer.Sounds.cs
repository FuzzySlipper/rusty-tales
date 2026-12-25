using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;

namespace RustyTales.Presentation.Scene;

/// <summary>What an area's voxels sound like where something cuts them and where pieces of them fall.</summary>
public sealed partial class VoxelAreaRenderer
{
    /// <summary>
    /// Metres a second at which what a cut takes out of a wall counts as struck. All of it goes at once, so this is what
    /// keeps a bullet's hole quieter than the shot.
    /// </summary>
    private const float CutSpeed = 2f;

    private readonly ImpactSounds _sounds;

    /// <summary>Where the pieces that fall move, or null where nothing breaks (tests).</summary>
    internal DynamicsWorld? Falling => _breaks?.World;

    /// <summary>The material each slot sounds as, without those that are silent.</summary>
    private readonly Dictionary<uint, uint> _sounding = [];

    /// <summary>Says what the slots in use sound like, and has the pieces that fall heard when any of them sounds.</summary>
    private void SyncSounds()
    {
        _sounding.Clear();
        foreach ((VoxelBlock block, uint slot) in _slots)
        {
            if (SlotMatters[slot].Sounds is ImpactMaterial sound)
            {
                _sounding[slot] = _sounds.MaterialOf(SceneResources.Of(_shown!.Rules, _shown.Set), sound, SurfaceSounds.HitsOf(_shown.Rules, _surfaceSet!, VoxelMatters.SurfaceOf(block)));
            }
        }

        _sounds.SetVoxels([.. _sounding.Select(entry => new ImpactVoxel(entry.Key, entry.Value))]);
        if (_sounding.Count > 0 && _breaks is not null)
        {
            _engine.Impacts.Listen(_breaks.World);
        }
    }

    /// <summary>
    /// Sounds a cut: one blow for each surface it went through, as heavy as what went of it. Where an earlier cut left a
    /// mark that is silent, the surface under the mark sounds.
    /// </summary>
    private void SoundCut(IEnumerable<(VoxelAddress At, uint Slot)> gone)
    {
        foreach (IGrouping<uint, VoxelAddress> part in gone.GroupBy(voxel => Heard(voxel.At, voxel.Slot), voxel => voxel.At))
        {
            if (!_sounding.TryGetValue(part.Key, out uint material))
            {
                continue;
            }

            int count = 0;
            Vector3 sum = Vector3.Zero;
            foreach (VoxelAddress at in part)
            {
                sum += new Vector3(at.X, at.Y, at.Z);
                count++;
            }

            float resolution = _voxels!.Resolution;
            float volume = count / (resolution * resolution * resolution);
            _sounds.Strike(new ImpactStrike(
                ((sum / count) + new Vector3(0.5f)) / resolution,
                material,
                0,
                volume * SlotMatters.DensityOf(part.Key),
                MathF.Cbrt(volume),
                CutSpeed));
        }

        uint Heard(VoxelAddress at, uint slot) => _sounding.ContainsKey(slot) ? slot : _beforeEdits.GetValueOrDefault(((int)at.X, (int)at.Y, (int)at.Z), slot);
    }
}
