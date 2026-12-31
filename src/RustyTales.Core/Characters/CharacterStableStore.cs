
using RustyTales.Kernel.Persistence;

namespace RustyTales.Core.Characters;

/// <summary>
/// Reads and writes the player's ruleset-bound character stable over an
/// <see cref="IStateStore"/>, shared cleanly between the Game, CLI and web hosts.
/// </summary>
public static class CharacterStableStore
{
    public const string Scope = "tales-stable";
    public const string Key = "roster";

    public static List<StableEntry> Load(IStateStore store, List<string> warnings) =>
        Load(store, warnings, out _);

    public static List<StableEntry> Load(IStateStore store, List<string> warnings, out int nextSequence)
    {
        byte[]? bytes = store.Load(Key);
        if (bytes is null)
        {
            nextSequence = 1;
            return [];
        }

        return CharacterRoster.Read(bytes, warnings, out nextSequence);
    }

    public static void Save(IStateStore store, IReadOnlyList<StableEntry> entries, int? nextSequence = null)
    {
        int persisted = 1;
        byte[]? previous = store.Load(Key);
        if (previous is not null)
        {
            List<string> ignored = [];
            CharacterRoster.Read(previous, ignored, out persisted);
        }

        int effective = Math.Max(persisted, nextSequence ?? 1);
        store.Save(Key, CharacterRoster.Write(entries, effective));
    }
}
