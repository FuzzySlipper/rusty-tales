using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>A body's members: who a hit lands on.</summary>
internal sealed partial class TacticalWorld
{
    /// <summary>
    /// <paramref name="struck"/> is hit by <paramref name="source"/> (a timed action or a
    /// projectile event): its hit operations run on the party member struck, then its
    /// on_hit event, with <see cref="TacticsTargeting.Struck"/> naming the body struck. The
    /// blow comes from (<paramref name="fromX"/>, <paramref name="fromY"/>): the striking
    /// body's cell, or the cell a projectile entered from.
    /// </summary>
    private void Hit(TacticalBody struck, Definition source, Actor? by, long? projectile, int fromX, int fromY)
    {
        BodyPlacement placement = PlacementOf(struck);
        Character? member = placement.Party ? StruckMember(struck, fromX, fromY) : null;
        _context.Emit(new BodyHitFact(Area.QualifiedId, struck.Id, placement.Name, member?.Name, by?.Body.Id, by?.Id, by?.Name, source.QualifiedId, projectile, struck.X, struck.Y, NowMs));
        if (member is not null && source.Json.TryGetProperty("hit", out _))
        {
            _context.RunOperations(source, "$.hit", member, null);
        }

        if (source.Json.TryGetProperty("on_hit", out _))
        {
            string? before = _state.Struck;
            _state.Struck = struck.Id;
            try
            {
                _context.RunChain((Definition)_context.Definitions.Reference(source, "$.on_hit"));
            }
            finally
            {
                _state.Struck = before;
            }
        }
    }
}
