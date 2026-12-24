namespace RustyTales.Core.Campaigns;

/// <summary>
/// Which voxels something befalls here and there, <paramref name="share"/> of them in all, above 0 and up to 1: worn
/// edges, scorched stone. A place always answers the same.
/// </summary>
public readonly struct VoxelPatches(float share)
{
    /// <summary>How much of a patch each voxel along it passes: patches are about eight voxels across.</summary>
    private const float Swell = 0.13f;

    /// <summary>How quickly a patch thins out toward its rim.</summary>
    private const float Ragged = 2.2f;

    /// <summary>The swell at which a patch begins, so that the share comes out as asked, by how often each swell occurs: within 0.02 of it.</summary>
    private readonly float _rim = 0.273f - (0.133f * MathF.Log(share / (1 - share)));

    /// <summary>Whether a voxel is one of them. They keep together in ragged patches.</summary>
    public bool Takes(int x, int y, int z) => Chance(x, y, z) < (Swells(x * Swell, y * Swell, z * Swell) - _rim) * Ragged;

    /// <summary>A number from 0 to 1 that belongs to a place.</summary>
    private static float Chance(int x, int y, int z)
    {
        uint h = unchecked(((uint)x * 0x9E3779B1u) ^ ((uint)y * 0x85EBCA77u) ^ ((uint)z * 0xC2B2AE3Du));
        h = unchecked((h ^ (h >> 15)) * 0x2C1B3C6Du);
        h = unchecked((h ^ (h >> 12)) * 0x297A2D39u);
        return ((h ^ (h >> 15)) >> 8) / 16777216f;
    }

    /// <summary>The same, changing smoothly from one place to the next.</summary>
    private static float Swells(float x, float y, float z)
    {
        (int x0, int y0, int z0) = ((int)MathF.Floor(x), (int)MathF.Floor(y), (int)MathF.Floor(z));
        (float u, float v, float w) = (Ease(x - x0), Ease(y - y0), Ease(z - z0));
        return float.Lerp(
            float.Lerp(float.Lerp(Chance(x0, y0, z0), Chance(x0 + 1, y0, z0), u), float.Lerp(Chance(x0, y0 + 1, z0), Chance(x0 + 1, y0 + 1, z0), u), v),
            float.Lerp(float.Lerp(Chance(x0, y0, z0 + 1), Chance(x0 + 1, y0, z0 + 1), u), float.Lerp(Chance(x0, y0 + 1, z0 + 1), Chance(x0 + 1, y0 + 1, z0 + 1), u), v),
            w);

        static float Ease(float t) => t * t * (3 - (2 * t));
    }
}
