using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>Interacting with the area (<see cref="InteractionDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Asking? _asking;
    private Interactions? _interactions;
    private AreaObjects? _areaObjects;

    /// <summary>The ask event kind and its conversation.</summary>
    public Asking Asking => _asking ??= new(this);

    /// <summary>interact and sector exits.</summary>
    public Interactions Interactions => _interactions ??= new(this);

    /// <summary>The area's objects and the verb-noun parser.</summary>
    public AreaObjects AreaObjects => _areaObjects ??= new(this);

    // The kernel-track Actors.cs (11560) keeps these helpers; the interaction classes reach them here.
    internal static int Distance(int x1, int y1, int x2, int y2) => Manhattan(x1, y1, x2, y2);

    internal static string ActorNames(IReadOnlyList<ActiveActor> actors) => FormatActorNames(actors);

    // ...and Actors.cs reaches the parser's actor-name matching and the ask through these.
    private static (ActiveActor Actor, Facing Direction)? FindMatchingAdjacentActor(IReadOnlyList<(ActiveActor Actor, Facing Direction)> adjacent, string token) => AreaObjects.FindMatchingAdjacentActor(adjacent, token);

    private static bool MatchesActorName(string token, string id, string name) => AreaObjects.MatchesActorName(token, id, name);

    private static string StripLeadingArticles(string phrase) => AreaObjects.StripLeadingArticles(phrase);

    private void OpenAsk(Definition ask, List<PlayFact> facts) => Asking.OpenAsk(ask, facts);
}
