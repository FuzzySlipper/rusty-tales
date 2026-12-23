using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>Unified view of one active static or runtime-spawned board object in an area.</summary>
public sealed record BoardObject(
    string AreaId,
    string Id,
    string Kind,
    string Name,
    int X,
    int Y,
    int Width,
    int Height,
    bool Blocking,
    bool Movable,
    bool Dynamic,
    bool Attached,
    int? Dx,
    int? Dy,
    string? Sprite,
    IReadOnlyList<string> Tags,
    IReadOnlyDictionary<string, string> State)
{
    public bool Covers(int cellX, int cellY) =>
        cellX >= X && cellX < X + Width && cellY >= Y && cellY < Y + Height;

    public IEnumerable<(int X, int Y)> Cells()
    {
        for (int dy = 0; dy < Height; dy++)
        {
            for (int dx = 0; dx < Width; dx++)
            {
                yield return (X + dx, Y + dy);
            }
        }
    }
}

/// <summary>Outcome of sliding a board object along a cardinal direction until blocked.</summary>
public sealed record ObjectSlideResult(
    string Id,
    int FromX,
    int FromY,
    int ToX,
    int ToY,
    int Distance,
    string StoppedBy,
    string? BlockerId);

/// <summary>One 4-connected component of board objects in an area (multi-cell footprints count once).</summary>
public sealed record BoardGroup(
    string Key,
    int Count,
    IReadOnlyList<string> Ids,
    IReadOnlyList<(int X, int Y)> Cells,
    IReadOnlyList<string> Tags);

/// <summary>Structured fact emitted when a grid board object is spawned, destroyed, moved, slid, attached, or detached.</summary>
public sealed record BoardObjectFact(
    string Action,
    string ObjectId,
    string ObjectKind,
    string AreaId,
    int X,
    int Y,
    int? FromX = null,
    int? FromY = null,
    int? Distance = null,
    string? StoppedBy = null,
    string? BlockerId = null) : PlayFact
{
    public override string Kind => "board_object";

    public override (string Key, object Value)? Details => ("board_object", new
    {
        action = Action,
        id = ObjectId,
        kind = ObjectKind,
        area = AreaId,
        x = X,
        y = Y,
        from_x = FromX,
        from_y = FromY,
        distance = Distance,
        stopped_by = StoppedBy,
        blocker_id = BlockerId,
    });

    public override string Describe() => Action switch
    {
        "spawn" => $"Spawned {ObjectId} ({ObjectKind}) at [{X}, {Y}].",
        "destroy" => $"Removed {ObjectId} ({ObjectKind}) from [{X}, {Y}].",
        "slide" => $"Slid {ObjectId} from [{FromX}, {FromY}] to [{X}, {Y}] ({Distance} cells, stopped by {StoppedBy}{(BlockerId is not null ? $":{BlockerId}" : "")}).",
        "move" => $"Moved {ObjectId} from [{FromX}, {FromY}] to [{X}, {Y}].",
        "attach" => $"Attached {ObjectId} at offset [{FromX}, {FromY}].",
        "detach" => $"Detached {ObjectId} at [{X}, {Y}].",
        _ => $"Updated {ObjectId} at [{X}, {Y}].",
    };
}

/// <summary>
/// Grid board occupancy and runtime object lifecycle (<c>#11790</c>): unified view over static
/// <c>area.objects</c> and runtime-spawned <see cref="DynamicWorldObject"/>s, multi-cell
/// footprints, blocking collision checks, party-attached carried pieces, and slide/move/spawn/destroy
/// operations usable from events, interactions, and bounded TypeScript.
/// </summary>
public sealed class BoardObjects(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    public static string KeyOf(string areaId, string objectId) => $"{areaId}@{objectId}";

    /// <summary>The behavior owner key of a board object: <c>board_object:&lt;area&gt;@&lt;id&gt;</c>, distinct per area.</summary>
    public static string BehaviorOwnerKey(string areaId, string objectId) =>
        BehaviorOwner.KeyOf(ScriptBehavior.BoardObjectOwner, KeyOf(areaId, objectId));

    /// <summary>
    /// The module behaviors attached to active object <paramref name="id"/> in <paramref name="area"/>, in dispatch order:
    /// a runtime object's own list, or the area object's authored <c>behaviors</c> (checked at load).
    /// </summary>
    public IReadOnlyList<BehaviorAttachment> BehaviorsOf(Definition area, string id)
    {
        if (State.Features.DynamicObjects.TryGetValue(KeyOf(area.QualifiedId, id), out DynamicWorldObject? dyn))
        {
            return dyn.Behaviors;
        }

        if (AuthoredObject(area, id) is not JsonElement obj || !obj.TryGetProperty("behaviors", out JsonElement list))
        {
            return [];
        }

        ScriptSet? scripts = Rules.Scripts;
        return BehaviorAttachments.Read(list, "$", ScriptBehavior.BoardObjectOwner, found => scripts?.FindBehavior(found), visible: null, (_, _) => { });
    }

    /// <summary>
    /// Reads a <c>spawn_object</c> operation's <c>behaviors</c> against the loaded behavior declarations, as
    /// <paramref name="attachingModule"/> (the module whose data or script runs the operation) may name them:
    /// its own behaviors and those of modules it requires directly, as for authored attachments.
    /// Returns the refusal naming every problem, or null with the attachments (null when the field is absent).
    /// </summary>
    public static string? SpawnBehaviors(RuleSet rules, string? attachingModule, JsonElement operation, string label, out List<BehaviorAttachment>? behaviors)
    {
        behaviors = null;
        if (!operation.TryGetProperty("behaviors", out JsonElement list))
        {
            return null;
        }

        ScriptSet? scripts = rules.Scripts;
        List<string> problems = [];
        behaviors = BehaviorAttachments.Read(
            list,
            "spawn_object.behaviors",
            ScriptBehavior.BoardObjectOwner,
            found => scripts?.FindBehavior(found),
            VisibleTo(rules, attachingModule),
            (at, message) => problems.Add($"{at}: {message}"));
        return problems.Count == 0 ? null : $"cannot spawn '{label}': {string.Join(" ", problems)}";
    }

    /// <summary>
    /// Whether <paramref name="id"/> names another object of <paramref name="area"/> already: an authored one (even
    /// removed, since its saved state stays under the key), a runtime one, or behavior state kept under the key.
    /// The authored object <paramref name="carried"/> was promoted from, carried back home, is not another object.
    /// </summary>
    private bool IdTakenIn(Definition area, string id, DynamicWorldObject? carried)
    {
        string key = KeyOf(area.QualifiedId, id);
        bool returningHome = carried?.PromotedFrom == area.QualifiedId
            && State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? vacated)
            && vacated.Removed;
        return (AuthoredObject(area, id) is not null && !returningHome)
            || State.Features.DynamicObjects.ContainsKey(key)
            || State.Domains.Get(ScriptsSection.Instance).Behaviors.ContainsKey(BehaviorOwnerKey(area.QualifiedId, id));
    }

    /// <summary>The modules <paramref name="module"/>'s data and scripts may name: itself and its direct requirements; null (any) for no module.</summary>
    internal static HashSet<string>? VisibleTo(RuleSet rules, string? module)
    {
        if (module is null || rules.Modules.FirstOrDefault(loaded => loaded.Manifest.Id == module) is not LoadedModule loaded)
        {
            return null;
        }

        HashSet<string> visible = new(StringComparer.Ordinal) { module };
        visible.UnionWith(loaded.Manifest.Requires.Select(requirement => requirement.Id));
        return visible;
    }

    private static JsonElement? AuthoredObject(Definition area, string id)
    {
        if (!area.Json.TryGetProperty("objects", out JsonElement objects) || objects.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement obj in objects.EnumerateArray())
        {
            if (obj.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String && idEl.GetString() == id)
            {
                return obj;
            }
        }

        return null;
    }

    /// <summary>What a behavior on a board object sees as <c>self.owner</c>, and its attachments; null when the object is gone.</summary>
    public BehaviorOwnerView? BehaviorOwnerView(string ownerId)
    {
        // Qualified area IDs never contain '@'; an object ID may, so the area ends at the first one.
        int at = ownerId.IndexOf('@');
        if (at <= 0 || Rules.Find(DefinitionTypes.Area, ownerId[..at], out _) is not Definition area)
        {
            return null;
        }

        // The owner lives as long as the object exists: hiding it or its when going false keeps its behaviors.
        string id = ownerId[(at + 1)..];
        if (FindExisting(area, id) is not BoardObject obj)
        {
            return null;
        }

        JsonObject info = new()
        {
            ["kind"] = ScriptBehavior.BoardObjectOwner,
            ["key"] = BehaviorOwner.KeyOf(ScriptBehavior.BoardObjectOwner, ownerId),
            ["area"] = area.QualifiedId,
            ["object"] = obj.Id,
            ["object_kind"] = obj.Kind,
            ["name"] = obj.Name,
            ["x"] = obj.X,
            ["y"] = obj.Y,
            ["here"] = string.Equals(State.Area.QualifiedId, area.QualifiedId, StringComparison.Ordinal),
        };
        return new BehaviorOwnerView(BehaviorsOf(area, id), JsonSerializer.SerializeToElement(info));
    }

    /// <summary>
    /// Offers <paramref name="verb"/> on board object <paramref name="id"/> to the behaviors attached to it, in
    /// attachment order, for a command path that doesn't go through the object verb parser (a systemic
    /// interaction rule). True when one took or refused it; then nothing else may run the verb.
    /// </summary>
    public bool DispatchAttachedVerb(Definition area, string id, string verb, string? item, DiceRoller dice, List<PlayFact> facts)
    {
        if (Find(area, id) is not BoardObject obj || BehaviorsOf(area, id).Count == 0)
        {
            return false;
        }

        CampaignContext context = runner.Context(dice, facts);
        Sdk.AreaObjectVerbQuery query = new(area.QualifiedId, obj.Id, obj.Name, obj.Kind, obj.Tags, obj.X, obj.Y, verb, item, null, obj.State);
        return context.Scripts?.DispatchBehaviorVerb(context, BehaviorOwnerKey(area.QualifiedId, obj.Id), Sdk.RpgHooks.AreaObjectVerb.ScriptFieldsOf(query)) == true;
    }

    /// <summary>Moves the behavior state and pending timers kept for an object from one area's key to another's.</summary>
    private void MoveBehaviors(string fromArea, string toArea, string id, List<PlayFact>? facts)
    {
        string from = BehaviorOwnerKey(fromArea, id);
        string to = BehaviorOwnerKey(toArea, id);
        (int instances, int timers) = State.Domains.Get(ScriptsSection.Instance).MoveOwner(from, to);
        if (instances > 0)
        {
            facts?.Add(new BehaviorOwnerFact("move", from, to, instances, timers));
        }
    }

    /// <summary>Drops the behavior state and pending timers kept for a removed object.</summary>
    private void ForgetBehaviors(string areaId, string id, List<PlayFact>? facts) =>
        ForgetBehaviors(KeyOf(areaId, id), facts);

    /// <summary>
    /// Removes the object whose board key is <paramref name="objectKey"/> from play for a removal that isn't
    /// <c>destroy_object</c> (a systemic <c>remove_object</c>, a removal spell): a runtime object is deleted outright,
    /// and either way its behavior state and timers go. True when no authored object has the key, so nothing is left
    /// to mark. A runtime object can share an authored object's key (a promoted copy back home, a replacement spawned
    /// after the authored one was destroyed); then the caller marks the authored one removed, or keeps its marker.
    /// </summary>
    public bool RemoveByKey(string objectKey, List<PlayFact>? facts)
    {
        if (State.Features.DynamicObjects.Remove(objectKey, out DynamicWorldObject? dyn))
        {
            State.Features.AttachedObjects.RemoveAll(a =>
                string.Equals(a.AreaId, dyn.AreaId, StringComparison.Ordinal)
                && string.Equals(a.Id, dyn.Id, StringComparison.Ordinal));
            facts?.Add(new BoardObjectFact("destroy", dyn.Id, dyn.Kind, dyn.AreaId, dyn.X, dyn.Y));
            ForgetBehaviors(objectKey, facts);
            return runner.Rules.Find(DefinitionTypes.Area, dyn.AreaId, out _) is not Definition home
                || AuthoredObject(home, dyn.Id) is null;
        }

        ForgetBehaviors(objectKey, facts);
        return false;
    }

    /// <summary>
    /// Drops the behavior state and pending timers kept for the object whose board key is <paramref name="objectKey"/>
    /// (<c>&lt;area&gt;@&lt;id&gt;</c>). Every path that removes an object from the world calls it, so a removed object's
    /// state never stays in the save and a later reveal starts it fresh.
    /// </summary>
    public void ForgetBehaviors(string objectKey, List<PlayFact>? facts)
    {
        string key = BehaviorOwner.KeyOf(ScriptBehavior.BoardObjectOwner, objectKey);
        (int instances, int timers) = State.Domains.Get(ScriptsSection.Instance).RemoveOwner(key);
        if (instances > 0)
        {
            facts?.Add(new BehaviorOwnerFact("clear", key, null, instances, timers));
        }
    }

    /// <summary>Whether <paramref name="area"/> opts into objects blocking movement by default (<c>area.board.objects_block</c>).</summary>
    public bool AreaObjectsBlockByDefault(Definition area) =>
        area.Json.TryGetProperty("board", out JsonElement board)
        && board.ValueKind == JsonValueKind.Object
        && board.TryGetProperty("objects_block", out JsonElement ob)
        && ob.ValueKind == JsonValueKind.True;

    /// <summary>Whether party-attached board pieces follow the party across area exits/doors (<c>area.board.carry_across_areas</c>, default true).</summary>
    public bool CarryAcrossAreas(Definition area) =>
        !(area.Json.TryGetProperty("board", out JsonElement board)
            && board.ValueKind == JsonValueKind.Object
            && board.TryGetProperty("carry_across_areas", out JsonElement carry)
            && carry.ValueKind == JsonValueKind.False);

    /// <summary>Configured viewport click behavior for <paramref name="area"/> (<c>area.board.click_mode</c>, default <c>"auto"</c>).</summary>
    public string ClickMode(Definition area) =>
        area.Json.TryGetProperty("board", out JsonElement board)
        && board.ValueKind == JsonValueKind.Object
        && board.TryGetProperty("click_mode", out JsonElement cm)
        && cm.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(cm.GetString())
            ? cm.GetString()!.Trim().ToLowerInvariant()
            : "auto";

    /// <summary>
    /// Handles a non-debug overhead/isometric board cell click (<c>click x y</c> or viewport pick):
    /// silently updates <c>world_camera.selected_cell</c>, asks <see cref="Sdk.RpgHooks.BoardCellClicked"/>,
    /// then inspects a clicked occupant/actor or steps to an orthogonally adjacent passable cell without
    /// emitting debug <see cref="WorldCameraFact"/> telemetry into the Journal.
    /// </summary>
    public void ClickCell(int x, int y, DiceRoller dice, List<PlayFact> facts)
    {
        Definition area = State.Area;
        AreaMap map = runner.Grid.Map(area);
        if (x < 0 || y < 0 || x >= map.Width || y >= map.Height)
        {
            return;
        }

        string mode = ClickMode(area);
        if (string.Equals(mode, "none", StringComparison.Ordinal))
        {
            return;
        }

        WorldCameraState camState = WorldCameraDomain.StateOf(State.Domains);
        camState.HasSelectedCell = true;
        camState.SelectedCellX = x;
        camState.SelectedCellY = y;

        if (string.Equals(mode, "select", StringComparison.Ordinal))
        {
            return;
        }

        BoardObject? obj = At(area, x, y);
        ActiveActor? actor = runner.Actors.InArea(area).FirstOrDefault(a => a.X == x && a.Y == y);
        int dist = Math.Abs(x - State.X) + Math.Abs(y - State.Y);
        bool passable = dist == 1 && CanStepToAdjacentCell(area, x, y);

        bool hookClaimed = runner.Context(dice, facts).TryAsk(
            Sdk.RpgHooks.BoardCellClicked,
            new Sdk.BoardCellClickedQuery(
                area.QualifiedId,
                x,
                y,
                State.X,
                State.Y,
                dist,
                obj?.Id ?? "",
                actor?.Id ?? "",
                passable),
            out Sdk.BoardCellClickedAnswer? hookAnswer);
        if (hookAnswer?.Handled == true || (hookClaimed && hookAnswer is null))
        {
            return;
        }

        // When carrying an attached piece on an orthogonally adjacent cell in a step-capable click mode,
        // clicking that passable cell steps in that direction (carrying the piece along) rather than inspecting it (#11880).
        bool stepIntoAttached = obj is { Attached: true }
            && actor is null
            && dist == 1
            && passable
            && mode is "auto" or "step_or_inspect";

        if (obj is not null && !stepIntoAttached)
        {
            if (!runner.AreaObjects.TryExecuteVerbNoun($"look at {obj.Id}", dice, facts, reportNearMiss: false))
            {
                string held = obj.Attached ? " (held)" : "";
                string kindNote = !string.Equals(obj.Kind, obj.Id, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(obj.Kind, obj.Name, StringComparison.OrdinalIgnoreCase)
                        ? $" ({obj.Kind})"
                        : "";
                facts.Add(new TextFact($"{obj.Name}{kindNote} at [{obj.X}, {obj.Y}]{held}."));
            }

            return;
        }

        if (actor is not null)
        {
            facts.Add(new TextFact($"{actor.Name} at [{actor.X}, {actor.Y}]."));
            return;
        }

        if (dist == 1 && passable && mode is "auto" or "step_or_inspect")
        {
            Facing dir = AreaObjects.DirectionFromTo(State.X, State.Y, x, y);
            string dirName = Facings.Name(dir);
            int beforeX = State.X;
            int beforeY = State.Y;
            Definition beforeArea = State.Area;
            runner.Grid.Go(dirName, dice, facts);
            if ((State.X != beforeX || State.Y != beforeY || State.Area != beforeArea)
                && !facts.Any(fact => fact is RefusedFact)
                && !State.Ended
                && !runner.NeedsPlayer())
            {
                runner.AdvanceExplorationTurn(dirName, "move", 1, dice, facts);
            }
        }
    }

    private bool CanStepToAdjacentCell(Definition area, int toX, int toY)
    {
        if (Math.Abs(toX - State.X) + Math.Abs(toY - State.Y) != 1)
        {
            return false;
        }

        if (!new AreaGrid(runner, area).CanStep(new Kernel.Grids.GridCell(State.X, State.Y), new Kernel.Grids.GridCell(toX, toY)))
        {
            return false;
        }

        if (Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap)
            && !runner.Grid.IsTilemapCellPassable(area, tilemap, toX, toY, out _))
        {
            return false;
        }

        HashSet<string> attachedIds = State.Features.AttachedObjects
            .Where(a => string.Equals(a.AreaId, area.QualifiedId, StringComparison.Ordinal))
            .Select(a => a.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (BlockingAt(area, toX, toY, attachedIds) is not null)
        {
            return false;
        }

        if (runner.Actors.InArea(area).Any(a => !a.Passable && a.X == toX && a.Y == toY))
        {
            return false;
        }

        if (attachedIds.Count > 0)
        {
            Facing dir = AreaObjects.DirectionFromTo(State.X, State.Y, toX, toY);
            if (!CanMovePartyWithAttachments(area, State.X, State.Y, toX, toY, dir, out _))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns all active static and runtime-spawned board objects in <paramref name="area"/>, sorted deterministically.</summary>
    public List<BoardObject> AllInArea(Definition area) => AllInArea(area, includeConcealed: false);

    /// <summary>
    /// The board objects in <paramref name="area"/>; with <paramref name="includeConcealed"/>, also those that
    /// still exist but are hidden or whose <c>when</c> is false now (only removed and destroyed ones are gone).
    /// </summary>
    internal List<BoardObject> AllInArea(Definition area, bool includeConcealed)
    {
        List<BoardObject> list = [];
        bool defaultBlock = AreaObjectsBlockByDefault(area);
        Dictionary<string, AttachedBoardObject> attachedById = new(StringComparer.Ordinal);
        foreach (AttachedBoardObject att in State.Features.AttachedObjects)
        {
            if (string.Equals(att.AreaId, area.QualifiedId, StringComparison.Ordinal))
            {
                attachedById[att.Id] = att;
            }
        }

        if (area.Json.TryGetProperty("objects", out JsonElement objects) && objects.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement obj in objects.EnumerateArray())
            {
                int objIdx = index++;
                if (!includeConcealed && obj.TryGetProperty("when", out _) && !runner.IsTrue(area, $"$.objects[{objIdx}].when"))
                {
                    continue;
                }

                string id = obj.GetProperty("id").GetString()!;
                bool gone = includeConcealed
                    ? State.Features.ObjectStates.TryGetValue(KeyOf(area.QualifiedId, id), out WorldObjectState? removedState) && removedState.Removed
                    : runner.AreaObjects.IsObjectConcealed(area, id, obj);
                if (gone)
                {
                    continue;
                }

                string key = KeyOf(area.QualifiedId, id);
                State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? state);
                (int x, int y) = runner.AreaObjects.EffectiveObjectCell(area, id, obj);
                (int width, int height) = ReadFootprint(obj);
                bool blocking = state?.Blocking
                    ?? (obj.TryGetProperty("blocking", out JsonElement blkEl) && blkEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? blkEl.GetBoolean()
                        : defaultBlock);
                bool movable = state?.Movable
                    ?? (!obj.TryGetProperty("movable", out JsonElement movEl) || movEl.ValueKind != JsonValueKind.False);
                string kind = state?.Kind
                    ?? (obj.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String
                        ? kindEl.GetString()!
                        : id);
                string name = state?.Name
                    ?? (obj.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString()!
                        : id);

                string? sprite = state?.Sprite;
                if (sprite is null && obj.TryGetProperty("sprite", out _))
                {
                    sprite = Rules.TryReference(area, $"$.objects[{objIdx}].sprite")?.QualifiedId;
                }

                List<string> tags = [];
                if (obj.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement t in tagsEl.EnumerateArray())
                    {
                        if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                        {
                            tags.Add(t.GetString()!);
                        }
                    }
                }

                if (state is not null)
                {
                    foreach (string removed in state.RemovedTags)
                    {
                        tags.RemoveAll(t => string.Equals(t, removed, StringComparison.OrdinalIgnoreCase));
                    }

                    foreach (string added in state.AddedTags)
                    {
                        if (!tags.Contains(added, StringComparer.OrdinalIgnoreCase))
                        {
                            tags.Add(added);
                        }
                    }
                }

                Dictionary<string, string> values = new(StringComparer.Ordinal);
                if (obj.TryGetProperty("states", out JsonElement statesEl) && statesEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty kv in statesEl.EnumerateObject())
                    {
                        if (kv.Value.ValueKind == JsonValueKind.String)
                        {
                            values[kv.Name] = kv.Value.GetString()!;
                        }
                    }
                }

                if (state is not null)
                {
                    foreach ((string k, string v) in state.Values)
                    {
                        values[k] = v;
                    }
                }

                attachedById.TryGetValue(id, out AttachedBoardObject? att);
                list.Add(new BoardObject(
                    area.QualifiedId,
                    id,
                    kind,
                    name,
                    x,
                    y,
                    width,
                    height,
                    blocking,
                    movable,
                    Dynamic: false,
                    Attached: att is not null,
                    Dx: att?.Dx,
                    Dy: att?.Dy,
                    Sprite: sprite,
                    Tags: tags,
                    State: values));
            }
        }

        foreach (DynamicWorldObject dyn in State.Features.DynamicObjects.Values)
        {
            if (!string.Equals(dyn.AreaId, area.QualifiedId, StringComparison.Ordinal))
            {
                continue;
            }

            attachedById.TryGetValue(dyn.Id, out AttachedBoardObject? att);
            list.Add(new BoardObject(
                dyn.AreaId,
                dyn.Id,
                dyn.Kind,
                dyn.Name,
                dyn.X,
                dyn.Y,
                dyn.Width,
                dyn.Height,
                dyn.Blocking,
                dyn.Movable,
                Dynamic: true,
                Attached: att is not null,
                Dx: att?.Dx,
                Dy: att?.Dy,
                Sprite: dyn.Sprite,
                Tags: dyn.Tags.ToList(),
                State: new Dictionary<string, string>(dyn.Values, StringComparer.Ordinal)));
        }

        list.Sort((a, b) =>
        {
            int c = a.Y.CompareTo(b.Y);
            if (c != 0) return c;
            c = a.X.CompareTo(b.X);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        });
        return list;
    }

    public BoardObject? Find(Definition area, string id) =>
        AllInArea(area).FirstOrDefault(o => string.Equals(o.Id, id, StringComparison.Ordinal));

    /// <summary>
    /// The object <paramref name="id"/> of <paramref name="area"/> while it exists, hidden or not (only removed and
    /// destroyed objects are gone): the lookup for changes by ID, such as destroying it or claiming its ID.
    /// </summary>
    public BoardObject? FindExisting(Definition area, string id) =>
        AllInArea(area, includeConcealed: true).FirstOrDefault(o => string.Equals(o.Id, id, StringComparison.Ordinal));

    /// <summary>Returns the blocking board object occupying (<paramref name="x"/>, <paramref name="y"/>), if any.</summary>
    public BoardObject? BlockingAt(Definition area, int x, int y, HashSet<string>? ignoreIds = null)
    {
        foreach (BoardObject obj in AllInArea(area))
        {
            if (!obj.Blocking)
            {
                continue;
            }

            if (ignoreIds is not null && ignoreIds.Contains(obj.Id))
            {
                continue;
            }

            if (obj.Covers(x, y))
            {
                return obj;
            }
        }

        return null;
    }

    /// <summary>Returns the blocking object at (<paramref name="x"/>, <paramref name="y"/>), or else the first active object there.</summary>
    public BoardObject? At(Definition area, int x, int y)
    {
        BoardObject? fallback = null;
        foreach (BoardObject obj in AllInArea(area))
        {
            if (!obj.Covers(x, y))
            {
                continue;
            }

            if (obj.Blocking)
            {
                return obj;
            }

            fallback ??= obj;
        }

        return fallback;
    }

    /// <summary>Returns all cells in <paramref name="area"/> currently occupied by blocking board objects.</summary>
    public HashSet<(int X, int Y)> BlockingCells(Definition area)
    {
        HashSet<(int X, int Y)> cells = [];
        foreach (BoardObject obj in AllInArea(area))
        {
            if (!obj.Blocking)
            {
                continue;
            }

            foreach ((int cx, int cy) in obj.Cells())
            {
                cells.Add((cx, cy));
            }
        }

        return cells;
    }

    /// <summary>
    /// Computes deterministic 4-connected groups over active board objects in <paramref name="area"/>.
    /// Multi-cell footprints count as 1 object; two objects are connected when any cell of one is
    /// orthogonally adjacent to any cell of the other.
    /// When <paramref name="filter"/> is non-empty, groups objects whose <c>kind</c> or <c>tags</c>
    /// match <paramref name="filter"/>; when null/empty, partitions by exact <c>kind</c>.
    /// </summary>
    public List<BoardGroup> ConnectedGroups(Definition area, string? filter = null, int minSize = 1, bool excludeAttached = false)
    {
        List<BoardObject> all = AllInArea(area);
        if (excludeAttached)
        {
            all = all.Where(o => !o.Attached).ToList();
        }

        List<BoardGroup> groups = [];
        if (!string.IsNullOrWhiteSpace(filter))
        {
            string key = filter.Trim();
            List<BoardObject> matched = all
                .Where(o => string.Equals(o.Kind, key, StringComparison.OrdinalIgnoreCase)
                    || o.Tags.Contains(key, StringComparer.OrdinalIgnoreCase))
                .ToList();
            CollectComponents(matched, key, minSize, groups);
        }
        else
        {
            foreach (IGrouping<string, BoardObject> bucket in all.GroupBy(o => o.Kind, StringComparer.Ordinal))
            {
                CollectComponents(bucket.ToList(), bucket.Key, minSize, groups);
            }
        }

        groups.Sort((a, b) =>
        {
            int c = b.Count.CompareTo(a.Count);
            if (c != 0) return c;
            (int ax, int ay) = a.Cells.Count > 0 ? a.Cells[0] : (0, 0);
            (int bx, int by) = b.Cells.Count > 0 ? b.Cells[0] : (0, 0);
            c = ay.CompareTo(by);
            if (c != 0) return c;
            c = ax.CompareTo(bx);
            if (c != 0) return c;
            return string.CompareOrdinal(a.Ids.Count > 0 ? a.Ids[0] : "", b.Ids.Count > 0 ? b.Ids[0] : "");
        });
        return groups;
    }

    private static void CollectComponents(List<BoardObject> candidates, string key, int minSize, List<BoardGroup> results)
    {
        if (candidates.Count == 0)
        {
            return;
        }

        // Map every covered cell to the indices of candidate objects occupying that cell.
        Dictionary<(int X, int Y), List<int>> cellOwners = [];
        for (int i = 0; i < candidates.Count; i++)
        {
            foreach ((int cx, int cy) in candidates[i].Cells())
            {
                if (!cellOwners.TryGetValue((cx, cy), out List<int>? list))
                {
                    list = [];
                    cellOwners[(cx, cy)] = list;
                }

                list.Add(i);
            }
        }

        bool[] visited = new bool[candidates.Count];
        Queue<int> queue = new();
        (int Dx, int Dy)[] dirs = [(0, -1), (1, 0), (0, 1), (-1, 0)];

        for (int i = 0; i < candidates.Count; i++)
        {
            if (visited[i])
            {
                continue;
            }

            visited[i] = true;
            queue.Enqueue(i);
            List<BoardObject> members = [];
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                BoardObject obj = candidates[cur];
                members.Add(obj);
                foreach ((int cx, int cy) in obj.Cells())
                {
                    foreach ((int dx, int dy) in dirs)
                    {
                        if (cellOwners.TryGetValue((cx + dx, cy + dy), out List<int>? neighbors))
                        {
                            foreach (int nb in neighbors)
                            {
                                if (!visited[nb])
                                {
                                    visited[nb] = true;
                                    queue.Enqueue(nb);
                                }
                            }
                        }
                    }
                }
            }

            if (members.Count < minSize)
            {
                continue;
            }

            members.Sort((a, b) =>
            {
                int c = a.Y.CompareTo(b.Y);
                if (c != 0) return c;
                c = a.X.CompareTo(b.X);
                return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
            });

            List<(int X, int Y)> cells = members
                .SelectMany(m => m.Cells())
                .Distinct()
                .OrderBy(p => p.Y)
                .ThenBy(p => p.X)
                .ToList();
            List<string> sharedTags = members
                .SelectMany(m => m.Tags)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(t => t, StringComparer.Ordinal)
                .ToList();

            results.Add(new BoardGroup(
                key,
                members.Count,
                members.Select(m => m.Id).ToList(),
                cells,
                sharedTags));
        }
    }

    public bool HasGroup(Definition area, string filter, int minSize) =>
        ConnectedGroups(area, filter, Math.Max(1, minSize)).Count > 0;

    public int GroupCount(Definition area, string filter, int minSize) =>
        ConnectedGroups(area, filter, Math.Max(1, minSize)).Count;

    public int LargestGroup(Definition area, string filter)
    {
        List<BoardGroup> groups = ConnectedGroups(area, filter, minSize: 1);
        return groups.Count == 0 ? 0 : groups[0].Count;
    }

    /// <summary>Returns the set of IDs of objects currently attached to the party in <paramref name="area"/>.</summary>
    public HashSet<string> AttachedIdsIn(Definition area)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (AttachedBoardObject att in State.Features.AttachedObjects)
        {
            if (string.Equals(att.AreaId, area.QualifiedId, StringComparison.Ordinal))
            {
                ids.Add(att.Id);
            }
        }

        return ids;
    }

    /// <summary>Checks whether a footprint [<paramref name="x"/>..<paramref name="x"/>+<paramref name="width"/>-1, <paramref name="y"/>..<paramref name="y"/>+<paramref name="height"/>-1] is clear of walls, impassable tiles, blocking actors, party (optional), and blocking objects.</summary>
    public bool IsFootprintClear(
        Definition area,
        int x,
        int y,
        int width,
        int height,
        HashSet<string>? ignoreIds,
        bool checkParty,
        out string stoppedBy,
        out string? blockerId)
    {
        AreaMap map = runner.Grid.Map(area);
        Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);
        for (int dy = 0; dy < height; dy++)
        {
            for (int dx = 0; dx < width; dx++)
            {
                int cx = x + dx;
                int cy = y + dy;
                if (!map.Contains(cx, cy))
                {
                    stoppedBy = "edge";
                    blockerId = null;
                    return false;
                }

                if (tilemap is not null && !runner.Grid.IsTilemapCellPassable(area, tilemap, cx, cy, out _))
                {
                    stoppedBy = "wall";
                    blockerId = null;
                    return false;
                }

                if (checkParty && area == State.Area && cx == State.X && cy == State.Y)
                {
                    stoppedBy = "party";
                    blockerId = "party";
                    return false;
                }

                if (runner.Actors.At(area, cx, cy).FirstOrDefault(a => !a.Passable) is ActiveActor actor)
                {
                    stoppedBy = "character";
                    blockerId = actor.Id;
                    return false;
                }

                if (BlockingAt(area, cx, cy, ignoreIds) is BoardObject other)
                {
                    stoppedBy = "object";
                    blockerId = other.Id;
                    return false;
                }
            }
        }

        stoppedBy = "clear";
        blockerId = null;
        return true;
    }

    /// <summary>Checks whether moving a footprint one step in <paramref name="direction"/> can cross all traversed cell edges without hitting walls or closed doors.</summary>
    private bool CanStepFootprintEdge(Definition area, AreaMap map, int fromX, int fromY, int width, int height, Facing direction, out string stoppedBy, bool allowUnlockedDoors = false)
    {
        for (int dy = 0; dy < height; dy++)
        {
            for (int dx = 0; dx < width; dx++)
            {
                int sx = fromX + dx;
                int sy = fromY + dy;
                (int nx, int ny) = map.StepFrom(sx, sy, direction);
                if (!map.Wrap && !map.Contains(nx, ny))
                {
                    stoppedBy = "edge";
                    return false;
                }

                Edge edge = AreaMap.EffectiveEdge(runner.Grid.EdgeFor(area, map, sx, sy, direction), direction);
                if (edge is Edge.Wall or Edge.Secret)
                {
                    stoppedBy = "wall";
                    return false;
                }

                if (edge == Edge.Door)
                {
                    if (!allowUnlockedDoors)
                    {
                        stoppedBy = "door";
                        return false;
                    }

                    (_, bool locked, _, _) = runner.Doors.DescribeEdge(area, new AreaEdge(sx, sy, direction));
                    if (locked)
                    {
                        stoppedBy = "locked door";
                        return false;
                    }
                }
            }
        }

        stoppedBy = "clear";
        return true;
    }

    /// <summary>Validates that moving the party from (<paramref name="fromX"/>, <paramref name="fromY"/>) to (<paramref name="toX"/>, <paramref name="toY"/>) keeps every attached piece clear of walls, edges, actors, and other blocking objects.</summary>
    public bool CanMovePartyWithAttachments(Definition area, int fromX, int fromY, int toX, int toY, Facing direction, out string? refusal)
    {
        refusal = null;
        HashSet<string> attachedIds = AttachedIdsIn(area);
        if (attachedIds.Count == 0)
        {
            return true;
        }

        AreaMap map = runner.Grid.Map(area);
        foreach (AttachedBoardObject att in State.Features.AttachedObjects)
        {
            if (!string.Equals(att.AreaId, area.QualifiedId, StringComparison.Ordinal))
            {
                continue;
            }

            if (Find(area, att.Id) is not BoardObject obj)
            {
                continue;
            }

            int oldX = fromX + att.Dx;
            int oldY = fromY + att.Dy;
            int newX = toX + att.Dx;
            int newY = toY + att.Dy;
            if (!CanStepFootprintEdge(area, map, oldX, oldY, obj.Width, obj.Height, direction, out string edgeStop, allowUnlockedDoors: true))
            {
                refusal = $"carrying {obj.Name} is blocked by a {edgeStop} to the {Facings.Name(direction)}.";
                return false;
            }

            if (!IsFootprintClear(area, newX, newY, obj.Width, obj.Height, attachedIds, checkParty: false, out string stop, out string? blocker))
            {
                // Also verify the carried object does not land on the party's new cell.
                refusal = $"carrying {obj.Name} is blocked to the {Facings.Name(direction)} ({stop}{(blocker is not null ? $": {blocker}" : "")}).";
                return false;
            }

            if (newX <= toX && toX < newX + obj.Width && newY <= toY && toY < newY + obj.Height)
            {
                refusal = $"carrying {obj.Name} would collide with your own position.";
                return false;
            }
        }

        return true;
    }

    /// <summary>Repositions all party-attached objects in <paramref name="area"/> to follow the party's new cell.</summary>
    public void MoveAttachmentsWithParty(Definition area, int newPartyX, int newPartyY)
    {
        AreaMap? map = area.Json.TryGetProperty("map", out _) ? runner.Grid.Map(area) : null;
        foreach (AttachedBoardObject att in State.Features.AttachedObjects)
        {
            if (!string.Equals(att.AreaId, area.QualifiedId, StringComparison.Ordinal))
            {
                continue;
            }

            int targetX = newPartyX + att.Dx;
            int targetY = newPartyY + att.Dy;
            if (map is not null && Find(area, att.Id) is BoardObject obj)
            {
                int stepDx = targetX - obj.X;
                int stepDy = targetY - obj.Y;
                Facing? stepDir = (stepDx, stepDy) switch
                {
                    (0, -1) => Facing.North,
                    (1, 0) => Facing.East,
                    (0, 1) => Facing.South,
                    (-1, 0) => Facing.West,
                    _ => null,
                };
                if (stepDir is Facing dir)
                {
                    for (int dy = 0; dy < obj.Height; dy++)
                    {
                        for (int dx = 0; dx < obj.Width; dx++)
                        {
                            int sx = obj.X + dx;
                            int sy = obj.Y + dy;
                            if (runner.Grid.BaseEdgeFor(area, map, sx, sy, dir) == Edge.Door)
                            {
                                AreaEdge canonical = new AreaEdge(sx, sy, dir).Canonical;
                                (_, bool locked, _, _) = runner.Doors.DescribeEdge(area, canonical);
                                if (!locked)
                                {
                                    State.OpenedDoors.Add(State.EdgeKey(area, canonical));
                                }
                            }
                        }
                    }
                }
            }

            SetObjectPositionInternal(area, att.Id, targetX, targetY);
        }
    }

    /// <summary>
    /// Brings party-attached pieces along when the party lands somewhere it didn't walk to. A piece that doesn't fit there is
    /// left behind, and all of them are without <paramref name="carry"/> or when <c>carry_across_areas</c> is off for either area.
    /// </summary>
    internal void HandleRelocation(Definition fromArea, Definition toArea, int destPartyX, int destPartyY, bool carry, List<PlayFact> facts)
    {
        if (State.Features.AttachedObjects.Count == 0)
        {
            return;
        }

        if (carry && fromArea == toArea)
        {
            MoveAttachmentsWithin(toArea, destPartyX, destPartyY);
            return;
        }

        if (!carry || !CarryAcrossAreas(fromArea) || !CarryAcrossAreas(toArea))
        {
            State.Features.AttachedObjects.RemoveAll(a => string.Equals(a.AreaId, fromArea.QualifiedId, StringComparison.Ordinal));
            return;
        }

        HashSet<string> attachedIds = AttachedIdsIn(fromArea);
        List<AttachedBoardObject> carried = State.Features.AttachedObjects
            .Where(a => string.Equals(a.AreaId, fromArea.QualifiedId, StringComparison.Ordinal))
            .ToList();
        foreach (AttachedBoardObject att in carried)
        {
            int targetX = destPartyX + att.Dx;
            int targetY = destPartyY + att.Dy;
            string oldKey = KeyOf(fromArea.QualifiedId, att.Id);
            State.Features.DynamicObjects.TryGetValue(oldKey, out DynamicWorldObject? carriedDyn);
            if (IdTakenIn(toArea, att.Id, carriedDyn))
            {
                // The destination already has an object by this ID (authored, spawned, or behavior state
                // kept under its key): leave the carried one behind, as for a blocked footprint, so neither
                // object's state or behaviors are overwritten.
                State.Features.AttachedObjects.Remove(att);
                continue;
            }

            if (State.Features.DynamicObjects.TryGetValue(oldKey, out DynamicWorldObject? dyn))
            {
                if (!IsFootprintClear(toArea, targetX, targetY, dyn.Width, dyn.Height, attachedIds, checkParty: true, out _, out _))
                {
                    // Leave it behind in the previous area if destination offset is blocked.
                    State.Features.AttachedObjects.Remove(att);
                    continue;
                }

                State.Features.DynamicObjects.Remove(oldKey);
                dyn.AreaId = toArea.QualifiedId;
                dyn.X = targetX;
                dyn.Y = targetY;
                State.Features.DynamicObjects[KeyOf(toArea.QualifiedId, dyn.Id)] = dyn;
                att.AreaId = toArea.QualifiedId;
                MoveBehaviors(fromArea.QualifiedId, toArea.QualifiedId, dyn.Id, facts);
            }
            else if (Find(fromArea, att.Id) is BoardObject staticObj)
            {
                // Promote static area object to a runtime object in the new area while removing it from the old area.
                if (!IsFootprintClear(toArea, targetX, targetY, staticObj.Width, staticObj.Height, attachedIds, checkParty: true, out _, out _))
                {
                    State.Features.AttachedObjects.Remove(att);
                    continue;
                }

                WorldObjectState oldState = GetOrCreateStaticState(fromArea, staticObj.Id);
                oldState.Removed = true;
                DynamicWorldObject migrated = new()
                {
                    AreaId = toArea.QualifiedId,
                    Id = staticObj.Id,
                    Kind = staticObj.Kind,
                    Name = staticObj.Name,
                    X = targetX,
                    Y = targetY,
                    Width = staticObj.Width,
                    Height = staticObj.Height,
                    Blocking = staticObj.Blocking,
                    Movable = staticObj.Movable,
                    Sprite = staticObj.Sprite,
                    PromotedFrom = fromArea.QualifiedId,
                };
                migrated.Tags.AddRange(staticObj.Tags);
                foreach ((string k, string v) in staticObj.State)
                {
                    migrated.Values[k] = v;
                }

                migrated.Behaviors.AddRange(BehaviorsOf(fromArea, staticObj.Id));
                State.Features.DynamicObjects[KeyOf(toArea.QualifiedId, migrated.Id)] = migrated;
                att.AreaId = toArea.QualifiedId;
                MoveBehaviors(fromArea.QualifiedId, toArea.QualifiedId, migrated.Id, facts);
            }
        }
    }

    private void MoveAttachmentsWithin(Definition area, int partyX, int partyY)
    {
        List<(AttachedBoardObject Attached, BoardObject Held)> moving = [];
        foreach (AttachedBoardObject att in State.Features.AttachedObjects.Where(a => a.AreaId == area.QualifiedId).ToList())
        {
            if (Find(area, att.Id) is BoardObject held)
            {
                moving.Add((att, held));
            }
            else
            {
                State.Features.AttachedObjects.Remove(att);
            }
        }

        // Pieces that move together keep clear of each other, but one that can't move stands in the way of the rest.
        int stopped;
        do
        {
            HashSet<string> movingIds = new(moving.Select(piece => piece.Held.Id), StringComparer.Ordinal);
            stopped = moving.RemoveAll(piece =>
            {
                (AttachedBoardObject att, BoardObject held) = piece;
                bool fits = IsFootprintClear(area, partyX + att.Dx, partyY + att.Dy, held.Width, held.Height, movingIds, checkParty: true, out _, out _);
                if (!fits)
                {
                    State.Features.AttachedObjects.Remove(att);
                }

                return !fits;
            });
        }
        while (stopped > 0);

        foreach ((AttachedBoardObject att, _) in moving)
        {
            SetObjectPositionInternal(area, att.Id, partyX + att.Dx, partyY + att.Dy);
        }
    }

    public string? Spawn(
        Definition area,
        string? id,
        string kind,
        string? name,
        int x,
        int y,
        int width,
        int height,
        bool? blocking,
        bool? movable,
        string? sprite,
        IReadOnlyList<string>? tags,
        IReadOnlyDictionary<string, string>? state,
        bool force,
        List<PlayFact> facts,
        out string? spawnedId,
        IReadOnlyList<BehaviorAttachment>? behaviors = null)
    {
        spawnedId = null;
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        bool doesBlock = blocking ?? AreaObjectsBlockByDefault(area);
        if (string.IsNullOrWhiteSpace(id))
        {
            State.Features.NextDynamicObjectSeq++;
            id = $"obj_{State.Features.NextDynamicObjectSeq.ToString(CultureInfo.InvariantCulture)}";
        }

        if (FindExisting(area, id) is not null)
        {
            return $"an object with id '{id}' already exists in {area.Name} (hidden objects keep their IDs).";
        }

        if (!force && doesBlock && !IsFootprintClear(area, x, y, w, h, ignoreIds: null, checkParty: true, out string stop, out string? blocker))
        {
            return $"cannot spawn '{id}' at [{x}, {y}]: blocked by {stop}{(blocker is not null ? $" ({blocker})" : "")}.";
        }

        AreaMap map = runner.Grid.Map(area);
        if (!map.Contains(x, y) || !map.Contains(x + w - 1, y + h - 1))
        {
            return $"cannot spawn '{id}' at [{x}, {y}]: footprint [{w}x{h}] is outside {area.Name}.";
        }

        DynamicWorldObject created = new()
        {
            AreaId = area.QualifiedId,
            Id = id,
            Kind = string.IsNullOrWhiteSpace(kind) ? id : kind,
            Name = string.IsNullOrWhiteSpace(name) ? (string.IsNullOrWhiteSpace(kind) ? id : kind) : name,
            X = x,
            Y = y,
            Width = w,
            Height = h,
            Blocking = doesBlock,
            Movable = movable ?? true,
            Sprite = string.IsNullOrWhiteSpace(sprite) ? null : sprite,
        };
        if (tags is not null)
        {
            foreach (string tag in tags)
            {
                if (!string.IsNullOrWhiteSpace(tag) && !created.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                {
                    created.Tags.Add(tag);
                }
            }
        }

        if (state is not null)
        {
            foreach ((string k, string v) in state)
            {
                created.Values[k] = v;
            }
        }

        if (behaviors is not null)
        {
            created.Behaviors.AddRange(behaviors);
        }

        // A new object under a reused id starts with fresh behavior and systemic condition state.
        ForgetBehaviors(area.QualifiedId, id, facts);
        string dynKey = KeyOf(area.QualifiedId, id);
        State.Features.ObjectStates.Remove($"dyn:{dynKey}");
        State.Features.DynamicObjects[dynKey] = created;
        State.Domains.Find(Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
        spawnedId = id;
        facts.Add(new BoardObjectFact("spawn", id, created.Kind, area.QualifiedId, x, y));
        return null;
    }

    public string? Destroy(Definition area, string id, List<PlayFact> facts)
    {
        if (FindExisting(area, id) is not BoardObject obj)
        {
            return $"no active object '{id}' exists in {area.Name}.";
        }

        State.Features.AttachedObjects.RemoveAll(a =>
            string.Equals(a.AreaId, area.QualifiedId, StringComparison.Ordinal)
            && string.Equals(a.Id, id, StringComparison.Ordinal));

        string key = KeyOf(area.QualifiedId, id);
        if (obj.Dynamic)
        {
            State.Features.DynamicObjects.Remove(key);
            State.Features.ObjectStates.Remove($"dyn:{key}");
            State.Domains.Find(Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
        }
        else
        {
            WorldObjectState st = GetOrCreateStaticState(area, id);
            st.Removed = true;
        }

        facts.Add(new BoardObjectFact("destroy", id, obj.Kind, area.QualifiedId, obj.X, obj.Y));
        ForgetBehaviors(area.QualifiedId, id, facts);
        return null;
    }

    /// <summary>
    /// Moves object <paramref name="id"/> to a cell, or <paramref name="distance"/> steps, each the way
    /// <paramref name="direction"/> gives from the cell it has reached; null there stops it.
    /// </summary>
    public string? Move(Definition area, string id, int? targetX, int? targetY, Func<int, int, Facing?>? direction, int distance, bool checkCollision, List<PlayFact> facts)
    {
        if (Find(area, id) is not BoardObject obj)
        {
            return $"no active object '{id}' exists in {area.Name}.";
        }

        int destX = obj.X;
        int destY = obj.Y;
        AreaMap map = runner.Grid.Map(area);
        HashSet<string> selfIgnore = new(StringComparer.Ordinal) { id };

        if (targetX is int tx && targetY is int ty)
        {
            if (!map.Contains(tx, ty) || !map.Contains(tx + obj.Width - 1, ty + obj.Height - 1))
            {
                return $"cannot move '{id}' to [{tx}, {ty}]: outside {area.Name}.";
            }

            if (checkCollision && !IsFootprintClear(area, tx, ty, obj.Width, obj.Height, selfIgnore, checkParty: true, out string stop, out string? blocker))
            {
                return $"cannot move '{id}' to [{tx}, {ty}]: blocked by {stop}{(blocker is not null ? $" ({blocker})" : "")}.";
            }

            destX = tx;
            destY = ty;
        }
        else if (direction is not null)
        {
            int steps = Math.Max(0, distance);
            for (int step = 0; step < steps; step++)
            {
                if (direction(destX, destY) is not Facing dir)
                {
                    break;
                }

                if (checkCollision && !CanStepFootprintEdge(area, map, destX, destY, obj.Width, obj.Height, dir, out string edgeStop))
                {
                    // An object stopped partway stays where it got to.
                    if (step > 0)
                    {
                        break;
                    }

                    return $"cannot move '{id}' {Facings.Name(dir)}: blocked by {edgeStop}.";
                }

                (int nx, int ny) = map.StepFrom(destX, destY, dir);
                if (!map.Contains(nx, ny) || !map.Contains(nx + obj.Width - 1, ny + obj.Height - 1))
                {
                    // An object stopped partway stays where it got to.
                    if (step > 0)
                    {
                        break;
                    }

                    return $"cannot move '{id}' {Facings.Name(dir)}: edge of {area.Name}.";
                }

                if (checkCollision && !IsFootprintClear(area, nx, ny, obj.Width, obj.Height, selfIgnore, checkParty: true, out string stop, out string? blocker))
                {
                    if (step == 0)
                    {
                        return $"cannot move '{id}' {Facings.Name(dir)}: blocked by {stop}{(blocker is not null ? $" ({blocker})" : "")}.";
                    }

                    break;
                }

                destX = nx;
                destY = ny;
            }
        }
        else
        {
            return "move_object needs either \"at\" or \"direction\".";
        }

        int fromX = obj.X;
        int fromY = obj.Y;
        SetObjectPositionInternal(area, id, destX, destY);
        if (State.Features.AttachedObjects.FirstOrDefault(a => string.Equals(a.AreaId, area.QualifiedId, StringComparison.Ordinal) && string.Equals(a.Id, id, StringComparison.Ordinal)) is AttachedBoardObject att)
        {
            att.Dx = destX - State.X;
            att.Dy = destY - State.Y;
        }

        facts.Add(new BoardObjectFact("move", id, obj.Kind, area.QualifiedId, destX, destY, fromX, fromY, Math.Abs(destX - fromX) + Math.Abs(destY - fromY)));
        return null;
    }

    /// <summary>Atomically exchanges the grid positions of two active board objects in <paramref name="area"/>.</summary>
    public string? Swap(
        Definition area,
        string firstId,
        string secondId,
        bool checkCollision,
        List<PlayFact> facts)
    {
        if (string.IsNullOrWhiteSpace(firstId) || string.IsNullOrWhiteSpace(secondId))
        {
            return "swap_objects requires both first and second object IDs.";
        }

        if (string.Equals(firstId, secondId, StringComparison.Ordinal))
        {
            return $"cannot swap '{firstId}' with itself.";
        }

        BoardObject? first = Find(area, firstId);
        if (first is null)
        {
            return $"no active object '{firstId}' exists in {area.Name}.";
        }

        BoardObject? second = Find(area, secondId);
        if (second is null)
        {
            return $"no active object '{secondId}' exists in {area.Name}.";
        }

        if (checkCollision)
        {
            HashSet<string> ignore = new(StringComparer.Ordinal) { first.Id, second.Id };
            if (!IsFootprintClear(area, second.X, second.Y, first.Width, first.Height, ignore, checkParty: true, out string stopA, out string? blockerA))
            {
                return $"cannot swap '{first.Id}' into [{second.X}, {second.Y}]: blocked by {stopA}{(blockerA is not null ? $" ({blockerA})" : "")}.";
            }

            if (!IsFootprintClear(area, first.X, first.Y, second.Width, second.Height, ignore, checkParty: true, out string stopB, out string? blockerB))
            {
                return $"cannot swap '{second.Id}' into [{first.X}, {first.Y}]: blocked by {stopB}{(blockerB is not null ? $" ({blockerB})" : "")}.";
            }

            if (first.Blocking && second.Blocking
                && second.X < first.X + second.Width
                && first.X < second.X + first.Width
                && second.Y < first.Y + second.Height
                && first.Y < second.Y + first.Height)
            {
                return $"cannot swap '{first.Id}' and '{second.Id}': swapped footprints would overlap.";
            }
        }

        int firstX = first.X;
        int firstY = first.Y;
        int secondX = second.X;
        int secondY = second.Y;
        SetObjectPositionInternal(area, first.Id, secondX, secondY);
        SetObjectPositionInternal(area, second.Id, firstX, firstY);
        SyncAttachedOffset(area, first.Id, secondX, secondY);
        SyncAttachedOffset(area, second.Id, firstX, firstY);
        facts.Add(new BoardObjectFact("move", first.Id, first.Kind, area.QualifiedId, secondX, secondY, firstX, firstY, Math.Abs(secondX - firstX) + Math.Abs(secondY - firstY)));
        facts.Add(new BoardObjectFact("move", second.Id, second.Kind, area.QualifiedId, firstX, firstY, secondX, secondY, Math.Abs(firstX - secondX) + Math.Abs(firstY - secondY)));
        return null;
    }

    private void SyncAttachedOffset(Definition area, string id, int destX, int destY)
    {
        if (State.Features.AttachedObjects.FirstOrDefault(a =>
            string.Equals(a.AreaId, area.QualifiedId, StringComparison.Ordinal)
            && string.Equals(a.Id, id, StringComparison.Ordinal)) is AttachedBoardObject att)
        {
            att.Dx = destX - State.X;
            att.Dy = destY - State.Y;
        }
    }

    public ObjectSlideResult? Slide(Definition area, string id, Facing direction, int maxDistance, List<PlayFact> facts, out string? error, DiceRoller? dice = null)
    {
        error = null;
        if (Find(area, id) is not BoardObject obj)
        {
            error = $"no active object '{id}' exists in {area.Name}.";
            return null;
        }

        // Sliding launches/releases the object if it was attached to the party.
        State.Features.AttachedObjects.RemoveAll(a =>
            string.Equals(a.AreaId, area.QualifiedId, StringComparison.Ordinal)
            && string.Equals(a.Id, id, StringComparison.Ordinal));

        AreaMap map = runner.Grid.Map(area);
        int fromX = obj.X;
        int fromY = obj.Y;
        int curX = fromX;
        int curY = fromY;
        int limit = maxDistance > 0 ? maxDistance : Math.Max(map.Width, map.Height);
        HashSet<string> selfIgnore = new(StringComparer.Ordinal) { id };
        string stoppedBy = "distance";
        string? blockerId = null;
        int moved = 0;

        for (int step = 0; step < limit; step++)
        {
            if (!CanStepFootprintEdge(area, map, curX, curY, obj.Width, obj.Height, direction, out string edgeStop))
            {
                stoppedBy = edgeStop;
                blockerId = null;
                break;
            }

            (int nx, int ny) = map.StepFrom(curX, curY, direction);
            if (!map.Contains(nx, ny) || !map.Contains(nx + obj.Width - 1, ny + obj.Height - 1))
            {
                stoppedBy = "edge";
                blockerId = null;
                break;
            }

            if (!IsFootprintClear(area, nx, ny, obj.Width, obj.Height, selfIgnore, checkParty: true, out string stop, out string? blocker))
            {
                stoppedBy = stop;
                blockerId = blocker;
                break;
            }

            curX = nx;
            curY = ny;
            moved++;
        }

        if (moved > 0)
        {
            SetObjectPositionInternal(area, id, curX, curY);
        }

        ObjectSlideResult result = new(id, fromX, fromY, curX, curY, moved, stoppedBy, blockerId);
        facts.Add(new BoardObjectFact("slide", id, obj.Kind, area.QualifiedId, curX, curY, fromX, fromY, moved, stoppedBy, blockerId));
        if (dice is not null)
        {
            runner.RaiseBoardObjectSlid(area, obj.Kind, direction, result, dice, facts);
        }

        return result;
    }

    public string? Attach(Definition area, string id, int? dx, int? dy, List<PlayFact> facts)
    {
        if (Find(area, id) is not BoardObject obj)
        {
            return $"no active object '{id}' exists in {area.Name}.";
        }

        if (!obj.Movable)
        {
            return $"{obj.Name} cannot be lifted or attached.";
        }

        int relDx = dx ?? (obj.X - State.X);
        int relDy = dy ?? (obj.Y - State.Y);
        AttachedBoardObject? existing = State.Features.AttachedObjects.FirstOrDefault(a =>
            string.Equals(a.AreaId, area.QualifiedId, StringComparison.Ordinal)
            && string.Equals(a.Id, id, StringComparison.Ordinal));
        if (existing is not null)
        {
            existing.Dx = relDx;
            existing.Dy = relDy;
        }
        else
        {
            State.Features.AttachedObjects.Add(new AttachedBoardObject
            {
                AreaId = area.QualifiedId,
                Id = id,
                Dx = relDx,
                Dy = relDy,
            });
        }

        SetObjectPositionInternal(area, id, State.X + relDx, State.Y + relDy);
        facts.Add(new BoardObjectFact("attach", id, obj.Kind, area.QualifiedId, State.X + relDx, State.Y + relDy, relDx, relDy));
        return null;
    }

    public int Detach(Definition area, string? id, List<PlayFact> facts)
    {
        int removed = 0;
        for (int i = State.Features.AttachedObjects.Count - 1; i >= 0; i--)
        {
            AttachedBoardObject att = State.Features.AttachedObjects[i];
            if (!string.Equals(att.AreaId, area.QualifiedId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(id) && !string.Equals(att.Id, id, StringComparison.Ordinal))
            {
                continue;
            }

            BoardObject? obj = Find(area, att.Id);
            State.Features.AttachedObjects.RemoveAt(i);
            removed++;
            facts.Add(new BoardObjectFact("detach", att.Id, obj?.Kind ?? att.Id, area.QualifiedId, obj?.X ?? (State.X + att.Dx), obj?.Y ?? (State.Y + att.Dy)));
        }

        return removed;
    }

    public string? SetState(
        Definition area,
        string id,
        string? key,
        string? value,
        string? sprite,
        bool? blocking,
        string? addTag,
        string? removeTag,
        string? kind = null,
        string? name = null,
        bool? movable = null)
    {
        if (Find(area, id) is not BoardObject obj)
        {
            return $"no active object '{id}' exists in {area.Name}.";
        }

        string storeKey = KeyOf(area.QualifiedId, id);
        if (obj.Dynamic && State.Features.DynamicObjects.TryGetValue(storeKey, out DynamicWorldObject? dyn))
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                if (value is null)
                {
                    dyn.Values.Remove(key);
                }
                else
                {
                    dyn.Values[key] = value;
                }
            }

            if (sprite is not null)
            {
                dyn.Sprite = string.IsNullOrWhiteSpace(sprite) ? null : sprite;
            }

            if (blocking is bool blk)
            {
                dyn.Blocking = blk;
            }

            if (movable is bool mov)
            {
                dyn.Movable = mov;
            }

            if (!string.IsNullOrWhiteSpace(kind))
            {
                dyn.Kind = kind;
            }

            if (!string.IsNullOrWhiteSpace(name))
            {
                dyn.Name = name;
            }

            if (!string.IsNullOrWhiteSpace(addTag) && !dyn.Tags.Contains(addTag, StringComparer.OrdinalIgnoreCase))
            {
                dyn.Tags.Add(addTag);
            }

            if (!string.IsNullOrWhiteSpace(removeTag))
            {
                dyn.Tags.RemoveAll(t => string.Equals(t, removeTag, StringComparison.OrdinalIgnoreCase));
            }

            return null;
        }

        WorldObjectState st = GetOrCreateStaticState(area, id);
        if (!string.IsNullOrWhiteSpace(key))
        {
            st.SetValue(key, value);
        }

        if (sprite is not null)
        {
            st.Sprite = string.IsNullOrWhiteSpace(sprite) ? null : sprite;
        }

        if (blocking is bool staticBlk)
        {
            st.Blocking = staticBlk;
        }

        if (movable is bool staticMov)
        {
            st.Movable = staticMov;
        }

        if (!string.IsNullOrWhiteSpace(kind))
        {
            st.Kind = kind;
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            st.Name = name;
        }

        if (!string.IsNullOrWhiteSpace(addTag))
        {
            st.RemovedTags.RemoveAll(t => string.Equals(t, addTag, StringComparison.OrdinalIgnoreCase));
            if (!st.AddedTags.Contains(addTag, StringComparer.OrdinalIgnoreCase))
            {
                st.AddedTags.Add(addTag);
            }
        }

        if (!string.IsNullOrWhiteSpace(removeTag))
        {
            st.AddedTags.RemoveAll(t => string.Equals(t, removeTag, StringComparison.OrdinalIgnoreCase));
            if (!st.RemovedTags.Contains(removeTag, StringComparer.OrdinalIgnoreCase))
            {
                st.RemovedTags.Add(removeTag);
            }
        }

        return null;
    }

    public JsonObject ProjectBoardSlice(Definition area)
    {
        AreaMap map = runner.Grid.Map(area);
        List<BoardObject> objects = AllInArea(area);
        JsonArray objArray = [];
        JsonArray attachedArray = [];

        foreach (BoardObject obj in objects)
        {
            JsonObject stateObj = [];
            foreach ((string k, string v) in obj.State.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                stateObj[k] = v;
            }

            JsonObject entry = new()
            {
                ["id"] = obj.Id,
                ["kind"] = obj.Kind,
                ["name"] = obj.Name,
                ["x"] = obj.X,
                ["y"] = obj.Y,
                ["width"] = obj.Width,
                ["height"] = obj.Height,
                ["blocking"] = obj.Blocking,
                ["movable"] = obj.Movable,
                ["dynamic"] = obj.Dynamic,
                ["attached"] = obj.Attached,
                ["dx"] = obj.Dx,
                ["dy"] = obj.Dy,
                ["sprite"] = obj.Sprite,
                ["tags"] = new JsonArray(obj.Tags.Select(t => (JsonNode)t).ToArray()),
                ["state"] = stateObj,
            };
            objArray.Add((JsonNode)entry);
            if (obj.Attached)
            {
                attachedArray.Add(JsonNode.Parse(entry.ToJsonString()));
            }
        }

        JsonArray groupsArray = [];
        foreach (BoardGroup group in ConnectedGroups(area, filter: null, minSize: 2))
        {
            groupsArray.Add((JsonNode)new JsonObject
            {
                ["key"] = group.Key,
                ["count"] = group.Count,
                ["ids"] = new JsonArray(group.Ids.Select(id => (JsonNode)id).ToArray()),
                ["cells"] = new JsonArray(group.Cells.Select(c => (JsonNode)new JsonArray(c.X, c.Y)).ToArray()),
                ["tags"] = new JsonArray(group.Tags.Select(t => (JsonNode)t).ToArray()),
            });
        }

        JsonArray actorsArray = [];
        foreach (ActiveActor actor in runner.Actors.InArea(area))
        {
            actorsArray.Add((JsonNode)new JsonObject
            {
                ["id"] = actor.Id,
                ["name"] = actor.Name,
                ["x"] = actor.X,
                ["y"] = actor.Y,
                ["state"] = actor.BehaviorState,
                ["movement"] = actor.Movement,
                ["sprite"] = actor.Sprite?.QualifiedId,
                ["acts_every_turns"] = actor.ActsEveryTurns,
                ["turns_until_act"] = actor.TurnsUntilAct,
                ["passable"] = actor.Passable,
                ["tags"] = new JsonArray((actor.Tags ?? []).Select(t => (JsonNode)t).ToArray()),
            });
        }

        return new JsonObject
        {
            ["area"] = area.QualifiedId,
            ["width"] = map.Width,
            ["height"] = map.Height,
            ["turns"] = State.ElapsedTurns,
            ["steps"] = State.ElapsedSteps,
            ["party"] = new JsonObject
            {
                ["x"] = State.X,
                ["y"] = State.Y,
                ["facing"] = Facings.Name(State.Facing),
            },
            ["objects"] = objArray,
            ["attached"] = attachedArray,
            ["groups"] = groupsArray,
            ["actors"] = actorsArray,
        };
    }

    private void SetObjectPositionInternal(Definition area, string id, int x, int y)
    {
        string key = KeyOf(area.QualifiedId, id);
        if (State.Features.DynamicObjects.TryGetValue(key, out DynamicWorldObject? dyn))
        {
            dyn.X = x;
            dyn.Y = y;
            return;
        }

        WorldObjectState st = GetOrCreateStaticState(area, id);
        st.X = x;
        st.Y = y;
    }

    private WorldObjectState GetOrCreateStaticState(Definition area, string id)
    {
        string key = KeyOf(area.QualifiedId, id);
        if (!State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? st))
        {
            st = new WorldObjectState();
            State.Features.ObjectStates[key] = st;
        }

        return st;
    }

    public static (int Width, int Height) ReadFootprint(JsonElement obj)
    {
        if (obj.TryGetProperty("footprint", out JsonElement fp) && fp.ValueKind == JsonValueKind.Array && fp.GetArrayLength() == 2)
        {
            int w = Math.Max(1, fp[0].GetInt32());
            int h = Math.Max(1, fp[1].GetInt32());
            return (w, h);
        }

        return (1, 1);
    }
}
