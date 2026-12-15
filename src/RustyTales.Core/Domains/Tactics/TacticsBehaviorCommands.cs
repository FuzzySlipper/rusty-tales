using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

internal static partial class TacticsCommands
{
    /// <summary><c>behaviors</c>: what each body with a behavior is doing and remembers.</summary>
    internal sealed class BehaviorsCommand : Command<bool>
    {
        public override string Verb => "behaviors";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["behaviors"];

        public override string Description => "In a tactical area, lists each body that acts on its own: its behavior's state and since when, the foe it is after, and where and when it last saw one.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1 && words[0].Equals("behaviors", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override void Run(DomainContext context, bool payload) => context.Emit(World(context)!.Behaviors());
    }
}
