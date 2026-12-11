using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Tests.Beacons;

/// <summary>
/// The catacomb's orders as a native-style C# domain, the twin of the tactics-orders fixture
/// script (tests/RustyTales.Tests/Fixtures/tactics/tactics-orders): it acts on the game only
/// through <see cref="DomainContext"/>, naming creatures, operations, events and actions by ID.
/// Whoever of the crew fells one of the dead is chilled by the grave, a dirge rises when a
/// body of the dead is beaten, and <c>loose</c> starts a javelin for every crew member.
/// </summary>
public sealed class GraveOrders : ITalesDomain
{
    private const string Catacomb = "tactics-crawler:catacomb";

    public string Id => "grave-orders";

    public string Description => "Test orders for the crawler's catacomb: the grave's chill, the dirge and loose.";

    public void Register(DomainRegistration domain)
    {
        domain.On(TacticsHooks.MemberDown, "grave-orders.chill", "The grave chills whoever of the crew fells one of the dead.", (context, down) =>
        {
            if (down.Area == Catacomb && !down.Party && down.By == "crew")
            {
                Refuse(context, context.RunOperations("tactics-rules:grave_chill", down.ByActor));
            }
        });
        domain.On(TacticsHooks.BodyDefeated, "grave-orders.dirge", "A dirge rises when a body of the dead is beaten.", (context, defeated) =>
        {
            if (defeated.Faction == "dead")
            {
                Refuse(context, context.RunEvent("tactics-rules:dirge"));
            }
        });
        domain.Command(new LooseCommand());
    }

    private static void Refuse(DomainContext context, string? why)
    {
        if (why is not null)
        {
            context.Emit(new RefusedFact(why));
        }
    }

    /// <summary><c>loose</c>: every crew member throws a javelin, each where it stands.</summary>
    private sealed class LooseCommand : Command<bool>
    {
        public override string Verb => "loose";

        public override IReadOnlyList<string> Syntax => ["loose"];

        public override string Description => "Every crew member throws a javelin.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            foreach (string member in context.Creatures())
            {
                Refuse(context, context.StartAction(member, "tactics-rules:javelin"));
            }
        }
    }
}
