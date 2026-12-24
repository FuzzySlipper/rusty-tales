namespace RustyTales.Core.Campaigns;

/// <summary>
/// What a campaign's play has changed about its areas' edges and cells, as it stood when something was built from it.
/// Asking whether it is still so costs one pass over what play has changed, where building an area's map costs all its edges.
/// </summary>
internal sealed class EdgeKnowledge
{
    private readonly HashSet<string> _secrets;
    private readonly HashSet<string> _illusions;
    private readonly HashSet<string> _doors;
    private readonly HashSet<string> _opened;
    private readonly HashSet<string> _closed;
    private readonly Dictionary<string, Edge> _overrides;

    public EdgeKnowledge(CampaignState state)
    {
        _secrets = new(state.FoundSecrets, StringComparer.Ordinal);
        _illusions = new(state.FoundIllusions, StringComparer.Ordinal);
        _doors = new(state.OpenedDoors, StringComparer.Ordinal);
        _opened = new(state.OpenedCells, StringComparer.Ordinal);
        _closed = new(state.ClosedCells, StringComparer.Ordinal);
        _overrides = new(state.EdgeOverrides, StringComparer.Ordinal);
    }

    public bool Holds(CampaignState state) =>
        Same(_secrets, state.FoundSecrets)
        && Same(_illusions, state.FoundIllusions)
        && Same(_doors, state.OpenedDoors)
        && Same(_opened, state.OpenedCells)
        && Same(_closed, state.ClosedCells)
        && Same(_overrides, state.EdgeOverrides);

    private static bool Same(HashSet<string> then, HashSet<string> now)
    {
        if (then.Count != now.Count)
        {
            return false;
        }

        foreach (string key in now)
        {
            if (!then.Contains(key))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Same(Dictionary<string, Edge> then, Dictionary<string, Edge> now)
    {
        if (then.Count != now.Count)
        {
            return false;
        }

        foreach ((string key, Edge edge) in now)
        {
            if (!then.TryGetValue(key, out Edge was) || was != edge)
            {
                return false;
            }
        }

        return true;
    }
}
