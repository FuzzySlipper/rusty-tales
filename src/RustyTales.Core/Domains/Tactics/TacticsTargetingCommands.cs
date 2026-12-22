using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>The targeting slice's text commands: what an action reaches, and who sees whom.</summary>
internal static partial class TacticsCommands
{
    public static IReadOnlyList<ICommand> Targeting { get; } =
    [
        new TargetsCommand(),
        new SightCommand(),
    ];

    /// <summary><c>targets &lt;action&gt; [actor]</c>: the bodies an action reaches and the one it would aim at.</summary>
    private sealed class TargetsCommand : Command<(string Action, string? Actor)>
    {
        public override string Verb => "targets";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["targets <action> [actor]"];

        public override string Description => "In a tactical area, lists the bodies an actor's action reaches now (how far ahead and to the side, and whether it sees each) and the one it would aim at.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string Action, string? Actor) payload)
        {
            payload = (words.Count >= 2 ? words[1] : "", words.Count == 3 ? words[2] : null);
            return words.Count is 2 or 3 && words[0].Equals("targets", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override void Run(DomainContext context, (string Action, string? Actor) payload)
        {
            TacticalWorld world = World(context)!;
            (TacticalWorld.Actor? actor, string? why) = world.FindActor(payload.Actor, ordered: false);
            if (actor is null)
            {
                context.Emit(new RefusedFact(why!));
                return;
            }

            if (TacticalWorld.FindAction(context.Definitions, [world.PlacementOf(actor.Body).Body], payload.Action) is not TimedAction action)
            {
                context.Emit(new RefusedFact(world.NoAction(actor, payload.Action)));
                return;
            }

            context.Emit(world.Targets(actor, action));
        }
    }

    /// <summary><c>sight [from] &lt;to&gt;</c>: whether one body sees another.</summary>
    private sealed class SightCommand : Command<(string? From, string To)>
    {
        public override string Verb => "sight";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["sight [from] <to>"];

        public override string Description => "In a tactical area, says whether one body (the party's by default) sees another, by ID, and what is in the way if not: a wall, or a body that blocks sight.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string? From, string To) payload)
        {
            payload = words.Count switch
            {
                2 => (null, words[1]),
                3 => (words[1], words[2]),
                _ => (null, ""),
            };
            return words.Count is 2 or 3 && words[0].Equals("sight", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override void Run(DomainContext context, (string? From, string To) payload)
        {
            TacticalWorld world = World(context)!;
            string? fromId = payload.From ?? world.Setup.Party?.Id;
            if (fromId is null)
            {
                context.Emit(new RefusedFact("this area has no party body; name who looks: sight <from> <to>."));
                return;
            }

            foreach (string id in new[] { fromId, payload.To })
            {
                if (world.BodyNamed(id) is null)
                {
                    context.Emit(new RefusedFact($"there is no body '{id}' here."));
                    return;
                }
            }

            context.Emit(world.Sight(world.BodyNamed(fromId)!, world.BodyNamed(payload.To)!));
        }
    }
}
