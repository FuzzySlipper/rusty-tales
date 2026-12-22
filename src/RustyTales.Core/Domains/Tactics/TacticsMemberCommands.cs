using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

internal static partial class TacticsCommands
{
    /// <summary><c>members</c>: each body's members, their tracks and whether they are down.</summary>
    internal sealed class MembersCommand : Command<bool>
    {
        public override string Verb => "members";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["members"];

        public override string Description => "In a tactical area, lists each body's members (the party's and every other body's characters) with their tracks and conditions and whether each is down, and the bodies defeated here.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1 && words[0].Equals("members", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override void Run(DomainContext context, bool payload) => context.Emit(World(context)!.Members());
    }
}
