using Rusty.Engine;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// What things sound like where they hit, scrape and fall, on the Engine's <c>Impacts</c>. The Engine has one list of
/// materials and voxel slots for all of it, so whatever sounds in a scene names its material here. Those that sound alike
/// are one, and with none the Engine makes and hears nothing.
/// </summary>
public sealed class ImpactSounds(IEngineContext engine, IModuleReader library) : IDisposable
{
    /// <summary>How long the Engine takes at the most to make a new material's sounds. Until then it is silent, so a blow waits.</summary>
    private const float MakingSeconds = 0.25f;

    /// <summary>
    /// How loud all of it is. A module's clips are recorded at full scale and play so; a heavy blow a few metres away is
    /// far below that as the Engine makes it, and a wall must be heard behind the shot that breaks it.
    /// </summary>
    private const float Volume = 2f;

    private readonly Dictionary<(ImpactMaterial Sound, string Hits), uint> _materials = [];
    private readonly List<ImpactHit> _hits = [];
    private readonly Dictionary<string, AudioClip?> _clips = [];
    private readonly Dictionary<uint, float> _making = [];
    private readonly List<ImpactStrike> _waiting = [];
    private ImpactVoxel[] _voxels = [];
    private bool _changed;

    /// <summary>How many materials sound now.</summary>
    public int Materials => _materials.Count;

    /// <summary>The last blow the Engine was given, for diagnostics and tests.</summary>
    public ImpactStrike? LastStrike { get; private set; }

    /// <summary>The number of what sounds as <paramref name="sound"/> does, whose own ID is left out.</summary>
    /// <param name="hits">Clips of single blows on it, mixed in with the Engine's.</param>
    public uint MaterialOf(ISceneResources resources, ImpactMaterial sound, IReadOnlyList<IDefinition>? hits = null)
    {
        (ImpactMaterial, string) key = (sound, hits is null ? string.Empty : string.Join('|', hits.Select(hit => KeyOf(resources, hit))));
        if (_materials.TryGetValue(key, out uint known))
        {
            return known;
        }

        uint material = _materials[key] = (uint)_materials.Count + 1;
        foreach (IDefinition hit in hits ?? [])
        {
            if (ClipOf(resources, hit) is AudioClip clip)
            {
                _hits.Add(new ImpactHit(material, clip));
            }
        }

        _making[material] = MakingSeconds;
        _changed = true;
        return material;
    }

    /// <summary>Says which voxel slots sound as which material, instead of those before.</summary>
    public void SetVoxels(ImpactVoxel[] voxels)
    {
        if (!_changed && _voxels.AsSpan().SequenceEqual(voxels))
        {
            return;
        }

        _voxels = voxels;
        _changed = true;
        Tell();
    }

    /// <summary>Sounds one blow that no solver sees.</summary>
    public void Strike(ImpactStrike strike)
    {
        Tell();
        if (_making.ContainsKey(strike.Material))
        {
            _waiting.Add(strike);
            return;
        }

        Give([strike]);
    }

    /// <summary>Lets the blows sound that waited for their material.</summary>
    public void Step(float seconds)
    {
        if (_making.Count == 0)
        {
            return;
        }

        foreach ((uint material, float left) in _making.ToArray())
        {
            if (left > seconds)
            {
                _making[material] = left - seconds;
                continue;
            }

            _making.Remove(material);
            Give([.. _waiting.Where(strike => strike.Material == material)]);
            _waiting.RemoveAll(strike => strike.Material == material);
        }
    }

    /// <summary>Forgets the blows that still wait: where they were struck is no longer shown.</summary>
    public void Leave() => _waiting.Clear();

    /// <summary>Forgets every material: the scene goes on with another area.</summary>
    public void Clear()
    {
        if (_materials.Count == 0 && _voxels.Length == 0)
        {
            return;
        }

        _materials.Clear();
        _hits.Clear();
        _making.Clear();
        Leave();
        _voxels = [];
        _changed = true;
        Tell();
    }

    public void Dispose()
    {
        // The Engine keeps the clips open while its materials name them.
        Clear();
        foreach (AudioClip? clip in _clips.Values)
        {
            clip?.Dispose();
        }

        _clips.Clear();
    }

    private void Give(ImpactStrike[] strikes)
    {
        if (strikes.Length > 0)
        {
            engine.Impacts.Strike(new ImpactStrikesRequest(strikes));
            LastStrike = strikes[^1];
        }
    }

    private void Tell()
    {
        if (_changed)
        {
            _changed = false;
            engine.Impacts.SetSounds(new ImpactSoundsRequest(
                _materials.Select(entry => entry.Key.Sound with { Id = entry.Value }).ToArray(),
                _voxels,
                _hits.ToArray()) with { Volume = Volume });
        }
    }

    private static string KeyOf(ISceneResources resources, IDefinition asset) => $"{asset.QualifiedId}@{resources.SourceOf(asset).CacheKey}";

    private AudioClip? ClipOf(ISceneResources resources, IDefinition asset)
    {
        string key = KeyOf(resources, asset);
        if (!_clips.TryGetValue(key, out AudioClip? clip))
        {
            string file = asset.Json.GetProperty("file").GetString()!;
            clip = _clips[key] = library.ReadModule(resources.SourceOf(asset).Location, bundle =>
            {
                using ContentReference reference = bundle.OpenReference(file);
                return engine.Audio.OpenClipFromContent(new AudioClipFromContentRequest(reference));
            });
        }

        return clip;
    }
}
