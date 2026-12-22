using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Kernel.Grids;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Those who follow someone: whoever they were told to, else whom they are bound to. They walk after them within an
/// area, and in another they are simply there beside them, as someone without a body always is on a map that runs on a
/// clock, where only bodies walk.
/// </summary>
public sealed partial class AreaActors
{
    /// <summary>Everyone who follows someone, in ID order, worked out from the campaign's characters.</summary>
    private List<(Character Who, string After)>? _followers;

    private long _followersOf;

    /// <summary>Whose place is being worked out from whom they follow, so that two who follow each other stay where they are.</summary>
    private readonly HashSet<string> _following = new(StringComparer.Ordinal);

    /// <summary>Whom someone follows, or whether they do, may have changed.</summary>
    internal void FollowersChanged() => _followers = null;

    private List<(Character Who, string After)> Followers()
    {
        CharacterCollection characters = State.Characters.AllCharacters;
        if (_followers is null || _followersOf != characters.Arrivals)
        {
            _followers = [.. characters.All.OrderBy(character => character.Id, StringComparer.Ordinal).SelectMany(character => After(character) is string after ? [(character, after)] : Array.Empty<(Character, string)>())];
            _followersOf = characters.Arrivals;
        }

        return _followers;
    }

    /// <summary>ID of whom <paramref name="character"/> goes after by itself, or null.</summary>
    private string? After(Character character)
    {
        if (character.Capabilities.Find(ActorsDomain.Behavior)?.Follows is string told)
        {
            return told.Length == 0 ? null : told;
        }

        return TemporaryCharacters.Of(character)?.BoundTo is string bound
            && (RoutineOf(character) is not Routine routine || !routine.Behavior.TryGetProperty("movement", out System.Text.Json.JsonElement movement) || movement.GetString() == "follow")
            ? bound
            : null;
    }

    /// <summary>Whom <paramref name="character"/> goes after now, or null: someone in a party goes where it does, whoever a group directs goes where that says, and whoever is down lies where they fell.</summary>
    private Character? Leader(Character character) =>
        character.Party is not { Together: true }
        && character.Waits == Waiting.No
        && After(character) is string after
        && State.Characters.AllCharacters.Find(after) is Character leader
        && !State.Party.Contains(character)
        && runner.Claims.DirectorOf(character) is null
        && !(character.HasVitals && Combat.DefeatedRule.Holds(runner.Rules, character))
            ? leader
            : null;

    /// <summary>Whether <paramref name="character"/> goes where the player's party does, after one of them or after someone who does.</summary>
    internal bool GoesWithPlayer(Character character)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (Character? leader = Leader(character); leader is not null && seen.Add(leader.Id); leader = Leader(leader))
        {
            if (State.Party.Contains(leader))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Where <paramref name="character"/> is as it goes after <paramref name="leader"/>, or null when they are on no map.</summary>
    private Going? GoingAfter(Character character, Character leader)
    {
        CharacterPosition? stored = character.Position;
        if (!_following.Add(character.Id))
        {
            return stored is null ? null : new Going(character, RoutineOf(character), CharacterBehavior.NoSlot, stored, stored);
        }

        try
        {
            return PlaceOf(leader) is CharacterPosition there
                ? new Going(character, RoutineOf(character), CharacterBehavior.NoSlot, there, stored?.Area == there.Area && Walks(character, there.Area) ? stored : Beside(there, NumberAfter(character, leader)), After: leader.Id)
                : null;
        }
        finally
        {
            _following.Remove(character.Id);
        }
    }

    private bool Walks(Character character, Definition area) =>
        !runner.EvaluateClock(area).RunsClock || Tactics.TacticsDomain.Find(State.Domains)?.HasBody(area.QualifiedId, character.Id) == true;

    /// <summary>Where <paramref name="character"/> stands who comes to be beside <paramref name="other"/> now, or null when they are on no map.</summary>
    internal CharacterPosition? BesideNow(Character character, Character other) =>
        PlaceOf(other) is CharacterPosition there ? Beside(there, NumberAfter(character, other)) : null;

    private CharacterPosition? PlaceOf(Character character) =>
        Whereabouts.Of(new CampaignContext(runner, null, []), character) is Whereabouts at && runner.Rules.Find(DefinitionTypes.Area, at.Area, out _) is Definition area
            ? new CharacterPosition(area, at.CellX, at.CellY, at.Facing, ContinuousAreaConfig.IsContinuous(area) ? new SpatialVec3(at.X, at.Y, at.Z) : null)
            : null;

    /// <summary>How many who follow <paramref name="leader"/> come before <paramref name="character"/>, so that each has a place of their own.</summary>
    private int NumberAfter(Character character, Character leader) =>
        Followers().TakeWhile(entry => entry.Who != character).Count(entry => entry.After == leader.Id);

    /// <summary>The cell beside <paramref name="at"/> that the one numbered <paramref name="number"/> takes, starting behind it, or the same one when it is walled in.</summary>
    private CharacterPosition Beside(CharacterPosition at, int number)
    {
        AreaMap map = runner.Grid.Map(at.Area);
        AreaGrid grid = new(runner, at.Area);
        Facing facing = at.Facing ?? Facing.North;
        List<(int X, int Y)> open = [];
        foreach (int turn in new[] { 2, 3, 1, 0 })
        {
            Facing way = Facings.Turn(facing, turn);
            (int x, int y) = map.StepFrom(at.X, at.Y, way);
            if (map.Contains(x, y) && grid.CanCross(at.X, at.Y, way))
            {
                open.Add((x, y));
            }
        }

        return open.Count == 0 ? at : at with { X = open[number % open.Count].X, Y = open[number % open.Count].Y, Point = null };
    }

    /// <summary>The cell someone steps to next on their way to stand beside whom they follow, or null to stay.</summary>
    private (int X, int Y)? StepAfter(ActiveActor actor, AreaMap map, AreaGrid grid, CellOccupancy occupied) =>
        actor.Going.After is null || CanContact(map, grid, actor.X, actor.Y, actor.HomeX, actor.HomeY)
            ? null
            : StepBeside(actor, map, grid, occupied, actor.HomeX, actor.HomeY);

    /// <summary>Someone who is put in another area than whom they follow, or on no map, stays there and follows them no longer.</summary>
    internal void PartFrom(Character character, CharacterPosition? to)
    {
        if (Leader(character) is Character leader && PlaceOf(leader)?.Area != to?.Area)
        {
            BehaviorCapability.For(character).Follows = "";
            FollowersChanged();
        }
    }

    /// <summary>A removed character is nobody's to follow any more.</summary>
    internal void Forget(string id)
    {
        foreach (Character character in Followers().Where(entry => entry.After == id).Select(entry => entry.Who).ToList())
        {
            if (character.Capabilities.Find(ActorsDomain.Behavior) is { Follows: string told } state && told == id)
            {
                state.Follows = null;
            }
        }

        FollowersChanged();
    }
}
