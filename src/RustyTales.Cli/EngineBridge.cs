using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Rusty.Engine;
using Rusty.Engine.Persistence;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Persistence;

namespace RustyTales.Cli;

/// <summary>
/// Thin CLI bridge to <see cref="Rusty.Engine"/> strictly for reading packaged
/// <c>.rpak</c> module containers and accessing Engine <c>--store</c> save slots.
/// Containers are read in process, only the entries a load asks for, rather
/// than through <c>rusty unpack-content</c>, which would unpack a whole art
/// pack to read its JSON; a container's identity alone, which <c>module pack</c>
/// and <c>module release</c> need after running <c>rusty pack-content</c>, comes
/// from <c>rusty inspect-content</c> (<see cref="ContentPacker.Identity"/>)
/// (rusty-goldbox #11933).
/// All CLI dice, combat simulation and campaign execution run on pure .NET
/// <see cref="RustyTales.Kernel.Random.DeterministicRandom.Shared"/>.
/// </summary>
internal sealed class CliBundleModuleSource : ModuleSource
{
    private readonly ProductContentBundle _bundle;
    private readonly List<string> _files;
    private readonly HashSet<string> _contains;

    public CliBundleModuleSource(ProductContentBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        _bundle = bundle;
        _files = [];
        foreach (ContentReferenceInfo entry in bundle.Entries.Span)
        {
            _files.Add(entry.Path);
        }

        _files.Sort(StringComparer.Ordinal);
        _contains = new HashSet<string>(_files, StringComparer.Ordinal);
        Location = bundle.Id;
        Identity = Hex(bundle.Identity);
    }

    public override string Location { get; }

    public override string Identity { get; }

    public override IReadOnlyList<string> ListFiles(string? module, List<ModuleDiagnostic> diagnostics) => _files;

    public override bool Contains(string relativePath) => _contains.Contains(relativePath);

    public override byte[] Read(string relativePath)
    {
        if (!_contains.Contains(relativePath))
        {
            throw new FileNotFoundException($"{Location} has no file {relativePath}.");
        }

        try
        {
            return _bundle.ReadBytes(relativePath).ToArray();
        }
        catch (EngineCallException exception)
        {
            throw new IOException(exception.Message, exception);
        }
    }

    public override string PathOf(string relativePath) => $"{Location}/{relativePath}";

    /// <summary>
    /// Each file under <paramref name="prefix"/>, by its path below it, with
    /// its SHA-256 as lower-case hex: from the container's inventory, so
    /// nothing is read.
    /// </summary>
    public Dictionary<string, string> Digests(string prefix = "")
    {
        Dictionary<string, string> digests = new(StringComparer.Ordinal);
        foreach (ContentReferenceInfo entry in _bundle.Entries.Span)
        {
            if (entry.Path.StartsWith(prefix, StringComparison.Ordinal))
            {
                digests[entry.Path[prefix.Length..]] = entry.HasSha256
                    ? Hex(entry.Sha256)
                    : Convert.ToHexStringLower(SHA256.HashData(Read(entry.Path)));
            }
        }

        return digests;
    }

    private static string Hex(ContentSha256 identity) =>
        string.Create(CultureInfo.InvariantCulture, $"{identity.Word0:x16}{identity.Word1:x16}{identity.Word2:x16}{identity.Word3:x16}");
}

internal sealed class CliContainerOpener(IContentService content) : IModuleContainerOpener
{
    public OpenedModuleContainer Open(string path)
    {
        try
        {
            ProductContentBundle bundle = ProductContentBundle.OpenContainer(content, path);
            return new OpenedModuleContainer(new CliBundleModuleSource(bundle), bundle);
        }
        catch (EngineCallException exception)
        {
            throw new IOException(exception.Message, exception);
        }
    }
}

internal sealed class CliEngineStateStore(IEngineContext engine, string scope) : IStateStore
{
    private readonly ProductStateStore<byte[]> _store = new(engine, scope, new Utf8Codec());

    public byte[]? Load(string key)
    {
        ProductStateLoad<byte[]> load = _store.Load(key);
        return load.Present ? load.State : null;
    }

    public void Save(string key, byte[] payload) => _store.Save(key, payload);

    public void Dispose() => _store.Dispose();

    private sealed class Utf8Codec : IProductStateCodec<byte[]>
    {
        public void Encode(in byte[] state, IBufferWriter<byte> destination) => destination.Write(state);

        public byte[] Decode(ReadOnlySpan<byte> payload) => payload.ToArray();
    }
}
