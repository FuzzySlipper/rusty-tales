using RustyTales.Core.Campaigns;
using Held = RustyTales.Core.Domains.Items.Held;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>One currently available verb action on an <c>area.objects</c> entry.</summary>
public sealed record ActiveObjectVerb(
    string Verb,
    string Label,
    string Command,
    bool Available,
    string? Hint);

/// <summary>One active interactive adventure object in the current area.</summary>
public sealed record ActiveAreaObject(
    int Index,
    string Id,
    string Name,
    int X,
    int Y,
    Facing? Direction,
    Definition? Sprite,
    IReadOnlyList<ActiveObjectVerb> Verbs,
    bool InReach = true);

/// <summary>Emitted when the party takes (or attempts to take) an item from an owned world object or actor.</summary>
public sealed record TheftFact(
    string SourceKind,
    string SourceId,
    string Owner,
    Definition? Item,
    bool Refused) : PlayFact
{
    public override string Kind => "world.theft";

    public override string Describe() => Refused
        ? $"Refused taking {Item?.Name ?? "item"} from {SourceKind}:{SourceId} (owned by {Owner})."
        : $"Took {Item?.Name ?? "item"} from {SourceKind}:{SourceId} (owned by {Owner}).";
}

/// <summary>An area's objects and their verbs, and the verb-noun parser that matches commands such as <c>pull lever</c> or <c>use key on door</c> to them.</summary>
public sealed class AreaObjects(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    private static readonly HashSet<string> ParserFillerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "to", "at", "on", "up", "down", "into", "onto", "in", "with", "past", "around", "over", "through", "from",
    };

    internal sealed record ParsedVerbCommand(
        string Verb,
        string ObjectToken,
        string? ItemToken,
        string? SpellToken,
        int? Member);

    private static readonly JsonElement EmptyObjectJson = JsonDocument.Parse("{}").RootElement;

    internal sealed record AreaObjectEntry(
        int Index,
        string Id,
        string Name,
        int X,
        int Y,
        bool InReach,
        Facing? Direction,
        JsonElement Json,
        Definition? Sprite,
        bool IsDynamic = false,
        string? DynamicKind = null);

    /// <summary>Returns whether <c>area.objects[objectIndex]</c> is currently visible according to its <c>when</c> guard.</summary>
    public bool IsObjectPropVisible(Definition area, int objectIndex)
    {
        if (!area.Json.TryGetProperty("objects", out JsonElement objects)
            || objectIndex < 0
            || objectIndex >= objects.GetArrayLength())
        {
            return false;
        }

        JsonElement obj = objects[objectIndex];
        if (obj.TryGetProperty("when", out _) && !runner.IsTrue(area, $"$.objects[{objectIndex}].when"))
        {
            return false;
        }

        string id = obj.GetProperty("id").GetString()!;
        return !IsObjectConcealed(area, id, obj);
    }

    internal bool IsObjectConcealed(Definition area, string id, JsonElement obj)
    {
        string key = $"{area.QualifiedId}@{id}";
        bool hidden = obj.TryGetProperty("hidden", out JsonElement hiddenEl) && hiddenEl.GetBoolean();
        if (State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? state))
        {
            if (state.Removed)
            {
                return true;
            }

            if (state.Hidden is bool hiddenOverride)
            {
                hidden = hiddenOverride;
            }
        }

        if (!hidden)
        {
            return false;
        }

        // Temporary reveal_hidden vision reveals concealed objects within radius without leaking after expiry.
        if (State.Features.HasVision("reveal_hidden", out int? revealRadius))
        {
            (int? originX, int? originY) = runner.Lighting.ActiveViewOrigin(area);
            if (originX is int vx && originY is int vy)
            {
                (int ox, int oy) = EffectiveObjectCell(area, id, obj);
                if (revealRadius is null || Math.Max(Math.Abs(ox - vx), Math.Abs(oy - vy)) <= revealRadius.Value)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public (int X, int Y) EffectiveObjectCell(Definition area, string id, JsonElement obj)
    {
        string key = $"{area.QualifiedId}@{id}";
        if (State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? state) && state.X is int ox && state.Y is int oy)
        {
            return (ox, oy);
        }

        JsonElement at = obj.GetProperty("at");
        return (at[0].GetInt32(), at[1].GetInt32());
    }

    /// <summary>Returns the owning continuous 3D pose of an <c>area.objects</c> entry (matching targeting and emissions).</summary>
    public (double X, double Y, double Z, double Radius, double Height) ResolveContinuousPose(Definition area, string id, JsonElement obj)
    {
        (int ox, int oy) = EffectiveObjectCell(area, id, obj);
        string key = $"{area.QualifiedId}@{id}";
        State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? objState);
        return Systemic.CoreTargetHelpers.ResolveObjectWorldPose(runner, area, obj, objState, ox, oy);
    }

    internal (JsonElement Object, int Index, string Key)? FindObjectById(Definition area, string objectId)
    {
        if (!area.Json.TryGetProperty("objects", out JsonElement objects))
        {
            return null;
        }

        int index = 0;
        foreach (JsonElement obj in objects.EnumerateArray())
        {
            if (string.Equals(obj.GetProperty("id").GetString(), objectId, StringComparison.Ordinal))
            {
                return (obj, index, $"{area.QualifiedId}@{objectId}");
            }

            index++;
        }

        return null;
    }

    /// <summary>Whether an owner string designates someone other than the party (neither empty, "none", nor "party").</summary>
    public static bool IsOwnedByOther(string? owner) =>
        !string.IsNullOrWhiteSpace(owner)
        && !string.Equals(owner, "none", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(owner, "party", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the current owner of <paramref name="objectId"/> in <paramref name="area"/> (or <c>"none"</c>).</summary>
    public string OwnerOfObject(Definition area, string objectId)
    {
        string key = $"{area.QualifiedId}@{objectId}";
        if (State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? state) && !string.IsNullOrWhiteSpace(state.Owner))
        {
            return state.Owner;
        }

        if (FindObjectById(area, objectId) is (JsonElement obj, _, _)
            && obj.TryGetProperty("owner", out JsonElement ownerEl)
            && ownerEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(ownerEl.GetString()))
        {
            return ownerEl.GetString()!;
        }

        return "none";
    }

    public string OwnerOfDoor(Definition area, string doorId)
    {
        if (area.Json.TryGetProperty("doors", out JsonElement doors))
        {
            foreach (JsonElement door in doors.EnumerateArray())
            {
                if (string.Equals(door.GetProperty("id").GetString(), doorId, StringComparison.Ordinal)
                    && door.TryGetProperty("owner", out JsonElement ownerEl)
                    && ownerEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(ownerEl.GetString()))
                {
                    return ownerEl.GetString()!;
                }
            }
        }

        return "none";
    }

    /// <summary>Who a character answers to: the party for one of its members, else <c>faction:&lt;id&gt;</c>, or "none".</summary>
    public string OwnerOfCharacter(string id) =>
        State.Characters.AllCharacters.Find(id) is not Character character ? "none"
            : State.Party.Contains(character) ? "party"
            : character.Faction is string faction ? $"faction:{faction}"
            : "none";

    /// <summary>Whose what <paramref name="character"/> wears and carries is: who they answer to, or else their own.</summary>
    internal string GoodsOwner(Character character) => OwnerOfCharacter(character.Id) is not "none" and string owner ? owner : $"character:{character.Id}";

    public string OwnerOfCell(Definition area, int x, int y)
    {
        if (runner.Grid.CellOf(area, x, y) is (JsonElement cell, _)
            && cell.TryGetProperty("owner", out JsonElement ownerEl)
            && ownerEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(ownerEl.GetString()))
        {
            return ownerEl.GetString()!;
        }

        return "none";
    }

    /// <summary>
    /// Resolves the owner of <paramref name="target"/> in <paramref name="area"/>:
    /// <c>"object:&lt;id&gt;"</c>, <c>"door:&lt;id&gt;"</c>, <c>"character:&lt;id&gt;"</c>, <c>"cell:&lt;x&gt;,&lt;y&gt;"</c>,
    /// or a bare ID checked against objects, doors, and characters in order. Returns <c>"none"</c> when unowned or unknown.
    /// </summary>
    public string OwnerOf(Definition area, string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return "none";
        }

        string trimmed = target.Trim();
        if (trimmed.StartsWith("object:", StringComparison.OrdinalIgnoreCase))
        {
            return OwnerOfObject(area, trimmed[7..]);
        }

        if (trimmed.StartsWith("door:", StringComparison.OrdinalIgnoreCase))
        {
            return OwnerOfDoor(area, trimmed[5..]);
        }

        if (trimmed.StartsWith("character:", StringComparison.OrdinalIgnoreCase))
        {
            return OwnerOfCharacter(trimmed["character:".Length..]);
        }

        if (trimmed.StartsWith("cell:", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = trimmed[5..].Split(',', StringSplitOptions.TrimEntries);
            return parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cx)
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cy)
                ? OwnerOfCell(area, cx, cy)
                : "none";
        }

        if (FindObjectById(area, trimmed) is not null)
        {
            return OwnerOfObject(area, trimmed);
        }

        string doorOwner = OwnerOfDoor(area, trimmed);
        if (!string.Equals(doorOwner, "none", StringComparison.Ordinal))
        {
            return doorOwner;
        }

        return OwnerOfCharacter(trimmed);
    }

    /// <summary>
    /// Returns (initializing from authored <c>items</c> on first access) the persisted contents and container
    /// policy of <paramref name="objectId"/> in <paramref name="area"/>, or null if the object does not exist.
    /// </summary>
    public (List<ItemCopy> Contents, int Spaces, decimal? MaxWeight, string Owner, string TheftPolicy, Definition? OnTheft, string Label)? ContainerOf(Definition area, string objectId)
    {
        if (FindObjectById(area, objectId) is not (JsonElement obj, int index, string key))
        {
            return null;
        }

        if (!State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? state))
        {
            state = new WorldObjectState();
            State.Features.ObjectStates[key] = state;
        }

        string owner = OwnerOfObject(area, objectId);
        if (state.Contents is null)
        {
            List<ItemCopy> initial = [];
            if (obj.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                string? stampOwner = string.Equals(owner, "none", StringComparison.OrdinalIgnoreCase) ? null : owner;
                int itemIndex = 0;
                foreach (JsonElement _ in itemsEl.EnumerateArray())
                {
                    Definition itemDef = Rules.Reference(area, $"$.objects[{index}].items[{itemIndex}]");
                    ItemCopy copy = ItemCopy.Default(itemDef);
                    if (stampOwner is not null)
                    {
                        copy = copy.WithOwner(stampOwner);
                    }

                    initial.Add(copy);
                    itemIndex++;
                }
            }

            state.LookInto(initial);
        }

        state.Balances ??= obj.TryGetProperty("balances", out JsonElement balances)
            ? balances.EnumerateObject().ToDictionary(money => money.Name[(money.Name.IndexOf(':', StringComparison.Ordinal) + 1)..], money => money.Value.GetDecimal(), StringComparer.Ordinal)
            : [];

        int spaces = 16;
        decimal? maxWeight = null;
        if (obj.TryGetProperty("container", out JsonElement containerEl) && containerEl.ValueKind == JsonValueKind.Object)
        {
            if (containerEl.TryGetProperty("spaces", out JsonElement spacesEl))
            {
                spaces = Math.Max(0, spacesEl.GetInt32());
            }

            if (containerEl.TryGetProperty("max_weight", out JsonElement weightEl))
            {
                maxWeight = weightEl.GetDecimal();
            }
        }

        string theftPolicy = obj.TryGetProperty("theft_policy", out JsonElement policyEl) && policyEl.ValueKind == JsonValueKind.String
            ? policyEl.GetString()!
            : "allow";
        Rules.References.TryGetValue((area, $"$.objects[{index}].on_theft"), out Definition? onTheft);
        string label = obj.GetProperty("name").GetString()!;
        return (state.Contents, spaces, maxWeight, owner, theftPolicy, onTheft, label);
    }

    /// <summary>
    /// Returns all active <c>area.objects</c> entries currently within reach of the party
    /// (on the party's cell or on an adjacent cell across an open edge), together with
    /// their active verb chips for <c>look</c> and the UI Context panel.
    /// </summary>
    public IReadOnlyList<ActiveAreaObject> ObjectsInReach()
    {
        return VisibleObjects().Where(o => o.InReach).ToList();
    }

    /// <summary>
    /// Returns all active <c>area.objects</c> entries in the current area, marking whether each
    /// is within reach and populating verbs for reachable objects. Callers applying fog-of-war
    /// or lighting filter on <see cref="ActiveAreaObject.X"/> and <see cref="ActiveAreaObject.Y"/>.
    /// </summary>
    public IReadOnlyList<ActiveAreaObject> VisibleObjects()
    {
        if (runner.Grid.IsDarkAtParty())
        {
            return [];
        }

        List<AreaObjectEntry> active = ActiveObjectsInArea(State.Area, reachableOnly: false);
        if (active.Count == 0)
        {
            return [];
        }

        List<ActiveAreaObject> result = new(active.Count);
        foreach (AreaObjectEntry entry in active)
        {
            bool effectiveInReach = entry.InReach;
            IReadOnlyList<ActiveObjectVerb> verbs;
            if (entry.InReach)
            {
                verbs = ActiveVerbsOf(entry);
            }
            else if (AreaActors.Distance(entry.X, entry.Y, State.X, State.Y) <= 1)
            {
                // Objects mounted on walls/impassable tiles (such as windows) may still be reachable by systemic interactions.
                List<ActiveObjectVerb> systemicVerbs = InteractionEngine.VisibleVerbsForObject(runner, entry.Id);
                if (systemicVerbs.Count > 0)
                {
                    effectiveInReach = true;
                    verbs = systemicVerbs;
                }
                else
                {
                    verbs = [];
                }
            }
            else
            {
                verbs = [];
            }

            result.Add(new ActiveAreaObject(
                entry.Index,
                entry.Id,
                entry.Name,
                entry.X,
                entry.Y,
                entry.Direction,
                entry.Sprite,
                verbs,
                effectiveInReach));
        }

        return result;
    }

    /// <summary>Whether the object verb parser can reach active object <paramref name="id"/> of <paramref name="area"/> now.</summary>
    internal bool IsInReach(Definition area, string id) =>
        ActiveObjectsInArea(area, reachableOnly: true).Any(entry => string.Equals(entry.Id, id, StringComparison.Ordinal));

    internal List<AreaObjectEntry> ActiveObjectsInArea(Definition area, bool reachableOnly, bool includeConcealed = false)
    {
        bool continuous = ContinuousAreaConfig.IsContinuous(area);
        AreaMap? map = continuous ? null : runner.Grid.Map(area);
        ContinuousAreaConfig? contConfig = continuous ? ContinuousAreaConfig.Read(area) : null;
        ContinuousReticleConfig? reticle = continuous ? (contConfig!.Reticle ?? ContinuousReticleConfig.Default) : null;
        ContinuousPoseState? contPose = continuous ? ContinuousWorldDomain.Find(State.Domains) : null;
        SpatialVec3 eye = continuous && contPose is not null
            ? new SpatialVec3(contPose.X, contPose.Y, contPose.Z + contConfig!.EyeHeight)
            : default;

        List<AreaObjectEntry> result = [];
        if (area.Json.TryGetProperty("objects", out JsonElement objects) && objects.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement obj in objects.EnumerateArray())
            {
                string path = $"$.objects[{index}]";
                if (obj.TryGetProperty("when", out _) && !runner.IsTrue(area, $"{path}.when"))
                {
                    index++;
                    continue;
                }

                string id = obj.GetProperty("id").GetString()!;
                if (!includeConcealed && IsObjectConcealed(area, id, obj))
                {
                    index++;
                    continue;
                }

                (int ox, int oy) = EffectiveObjectCell(area, id, obj);
                Facing? direction = null;
                bool inReach;
                if (continuous && contPose is not null && reticle is not null)
                {
                    string objKey = Systemic.StimulusEngine.ObjectKey(area.QualifiedId, id);
                    State.Features.ObjectStates.TryGetValue(objKey, out WorldObjectState? objState);
                    (double wx, double wy, double wz, double rad, double h) = Systemic.CoreTargetHelpers.ResolveObjectWorldPose(runner, area, obj, objState, ox, oy);
                    ox = (int)Math.Floor(wx);
                    oy = (int)Math.Floor(wy);
                    WorldTarget probe = new()
                    {
                        Place = Conditions.EntityPlace.AreaObject(area.QualifiedId, id).Key,
                        Name = id,
                        Kind = "object",
                        AreaId = area.QualifiedId,
                        Position = new WorldPoint(area.QualifiedId, wx, wy, wz),
                        Extents = (rad, rad, h),
                        Tags = new HashSet<string>(),
                    };
                    inReach = ContinuousSpatialTargeting.DistanceToTarget(eye, probe) <= reticle.Reach + 1e-6
                        && ContinuousSpatialTargeting.HasSight(runner, area, eye, probe);
                }
                else
                {
                    inReach = ox == State.X && oy == State.Y;
                    if (!inReach && AreaActors.Distance(ox, oy, State.X, State.Y) == 1)
                    {
                        Facing dir = DirectionFromTo(State.X, State.Y, ox, oy);
                        if (runner.Grid.EdgeFor(map!, State.X, State.Y, dir) == Edge.Open)
                        {
                            inReach = true;
                            direction = dir;
                        }
                    }
                }

                if (reachableOnly && !inReach)
                {
                    index++;
                    continue;
                }

                string name = obj.GetProperty("name").GetString()!;
                Definition? sprite = obj.TryGetProperty("sprite", out _)
                    ? Rules.Reference(area, $"{path}.sprite")
                    : null;
                result.Add(new AreaObjectEntry(index, id, name, ox, oy, inReach, direction, obj, sprite));
                index++;
            }
        }

        // Include runtime-spawned board objects (spawn_object) alongside static area.objects.
        List<DynamicWorldObject> dynamics = State.Features.DynamicObjects.Values
            .Where(d => string.Equals(d.AreaId, area.QualifiedId, StringComparison.Ordinal))
            .OrderBy(d => d.Y)
            .ThenBy(d => d.X)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToList();
        foreach (DynamicWorldObject dyn in dynamics)
        {
            int ox = dyn.X;
            int oy = dyn.Y;
            Facing? direction = null;
            bool inReach;
            if (continuous && contPose is not null && reticle is not null)
            {
                double wx = ox + (dyn.Width * 0.5);
                double wy = oy + (dyn.Height * 0.5);
                double wz = runner.World.Ground(new WorldPoint(area.QualifiedId, wx, wy));
                WorldTarget probe = new()
                {
                    Place = Conditions.EntityPlace.AreaObject(area.QualifiedId, dyn.Id).Key,
                    Name = dyn.Name,
                    Kind = "object",
                    AreaId = area.QualifiedId,
                    Position = new WorldPoint(area.QualifiedId, wx, wy, wz),
                    Extents = (dyn.Width * 0.45, dyn.Height * 0.45, 0.9),
                    Tags = new HashSet<string>(),
                };
                inReach = ContinuousSpatialTargeting.DistanceToTarget(eye, probe) <= reticle.Reach + 1e-6
                    && ContinuousSpatialTargeting.HasSight(runner, area, eye, probe);
            }
            else
            {
                inReach = State.X >= ox && State.X < ox + dyn.Width && State.Y >= oy && State.Y < oy + dyn.Height;
                if (!inReach)
                {
                    // Multi-cell footprints count as in reach if any covered cell is orthogonally adjacent across an open edge.
                    for (int dy = 0; dy < dyn.Height && !inReach; dy++)
                    {
                        for (int dx = 0; dx < dyn.Width && !inReach; dx++)
                        {
                            int cx = ox + dx;
                            int cy = oy + dy;
                            if (AreaActors.Distance(cx, cy, State.X, State.Y) == 1)
                            {
                                Facing dir = DirectionFromTo(State.X, State.Y, cx, cy);
                                if (runner.Grid.EdgeFor(map!, State.X, State.Y, dir) == Edge.Open)
                                {
                                    inReach = true;
                                    direction = dir;
                                }
                            }
                        }
                    }
                }
            }

            if (reachableOnly && !inReach)
            {
                continue;
            }

            Definition? sprite = !string.IsNullOrWhiteSpace(dyn.Sprite)
                ? Rules.Find(DefinitionTypes.Asset, dyn.Sprite, out _)
                : null;
            result.Add(new AreaObjectEntry(-1, dyn.Id, dyn.Name, ox, oy, inReach, direction, EmptyObjectJson, sprite, IsDynamic: true, DynamicKind: dyn.Kind));
        }

        return result;
    }

    internal static Facing DirectionFromTo(int fromX, int fromY, int toX, int toY)
    {
        int dx = toX - fromX;
        int dy = toY - fromY;
        if (dx == 1)
        {
            return Facing.East;
        }

        if (dx == -1)
        {
            return Facing.West;
        }

        return dy < 0 ? Facing.North : Facing.South;
    }

    internal List<ActiveObjectVerb> ActiveVerbsOf(AreaObjectEntry entry)
    {
        List<ActiveObjectVerb> list = [];
        bool hasLook = false;
        if (entry.Json.TryGetProperty("verbs", out JsonElement verbs))
        {
            int verbIndex = 0;
            foreach (JsonElement rule in verbs.EnumerateArray())
            {
                string rulePath = $"$.objects[{entry.Index}].verbs[{verbIndex}]";
                if (!IsVerbRuleActive(State.Area, entry, verbIndex, rule, rulePath))
                {
                    verbIndex++;
                    continue;
                }

                string verb = rule.GetProperty("verb").GetString()!.Trim().ToLowerInvariant();
                if (verb == "look")
                {
                    hasLook = true;
                }

                Definition? reqItem = rule.TryGetProperty("requires_item", out _)
                    ? Rules.Reference(State.Area, $"{rulePath}.requires_item")
                    : null;
                Definition? reqSpell = rule.TryGetProperty("requires_spell", out _)
                    ? Rules.Reference(State.Area, $"{rulePath}.requires_spell")
                    : null;

                (bool available, string? hint) = EvaluateVerbAvailability(reqItem, reqSpell);
                string command = BuildVerbCommand(verb, entry.Id, reqItem, reqSpell);
                string label = rule.TryGetProperty("label", out JsonElement labelEl)
                    ? labelEl.GetString()!
                    : BuildVerbLabel(verb, entry.Name, reqItem, reqSpell);
                list.Add(new ActiveObjectVerb(verb, label, command, available, hint));
                verbIndex++;
            }
        }

        if (!hasLook && (entry.IsDynamic || (entry.Json.TryGetProperty("description", out JsonElement descEl) && !string.IsNullOrWhiteSpace(descEl.GetString()))))
        {
            list.Insert(0, new ActiveObjectVerb("look", $"Look: {entry.Name}", $"look at {entry.Id}", Available: true, Hint: null));
        }

        // Merge applicable systemic interaction verbs (e.g. `vent window_north`, `use water_flask on curtain`).
        HashSet<string> existingVerbs = new(list.Select(v => v.Verb), StringComparer.OrdinalIgnoreCase);
        list.AddRange(InteractionEngine.VisibleVerbsForObject(runner, entry.Id, existingVerbs));

        return list;
    }

    internal bool IsVerbRuleActive(Definition area, AreaObjectEntry entry, int verbIndex, JsonElement rule, string rulePath)
    {
        if (rule.TryGetProperty("when", out _) && !runner.IsTrue(area, $"{rulePath}.when"))
        {
            return false;
        }

        if (rule.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean())
        {
            string key = ObjectVerbFiredKey(area, entry.Id, verbIndex);
            if (State.Fired.Contains(key))
            {
                return false;
            }
        }

        return true;
    }

    internal static string ObjectVerbFiredKey(Definition area, string objectId, int verbIndex) =>
        $"obj:{area.QualifiedId}:{objectId}:{verbIndex}";

    internal (bool Available, string? Hint) EvaluateVerbAvailability(Definition? reqItem, Definition? reqSpell)
    {
        if (reqItem is not null && !State.CarriedItems.Contains(reqItem))
        {
            return (false, $"Requires {reqItem.Name}");
        }

        if (reqSpell is not null)
        {
            Character? caster = State.Party.FirstOrDefault(member => SpellAccess.HasSpell(Rules, State, member, reqSpell));
            if (caster is null)
            {
                return (false, $"Requires spell {reqSpell.Name}");
            }

            if (runner.Spells.FieldSpellProblem(caster, reqSpell) is string problem)
            {
                return (false, problem);
            }
        }

        return (true, null);
    }

    internal static string BuildVerbCommand(string verb, string objectId, Definition? reqItem, Definition? reqSpell)
    {
        if (verb == "look")
        {
            return $"look at {objectId}";
        }

        if (verb == "cast" && reqSpell is not null)
        {
            return $"cast {reqSpell.Id} at {objectId}";
        }

        if (reqItem is not null)
        {
            return verb switch
            {
                "throw" => $"throw {reqItem.Id} at {objectId}",
                "give" => $"give {reqItem.Id} to {objectId}",
                "use" => $"use {reqItem.Id} on {objectId}",
                _ => $"{verb} {objectId}",
            };
        }

        return $"{verb} {objectId}";
    }

    internal static string BuildVerbLabel(string verb, string objectName, Definition? reqItem, Definition? reqSpell)
    {
        string capVerb = Capitalize(verb);
        if (verb == "cast" && reqSpell is not null)
        {
            return $"Cast {reqSpell.Name}: {objectName}";
        }

        if (reqItem is not null)
        {
            return verb switch
            {
                "throw" => $"Throw {reqItem.Name}: {objectName}",
                "give" => $"Give {reqItem.Name}: {objectName}",
                "use" => $"Use {reqItem.Name}: {objectName}",
                _ => $"{capVerb}: {objectName}",
            };
        }

        return $"{capVerb}: {objectName}";
    }

    internal static string Capitalize(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return char.ToUpper(text[0], CultureInfo.InvariantCulture) + text[1..];
    }

    /// <summary>
    /// Handles natural one-shot or in-conversation <c>ask &lt;name&gt; about &lt;topic&gt;</c>
    /// and <c>tell &lt;name&gt; about &lt;topic&gt;</c> phrases.
    /// </summary>
    internal bool TryAskAbout(string parsedRest, DiceRoller dice, List<PlayFact> facts, string? rawRest = null, string verb = "")
    {
        int aboutIdx = parsedRest.IndexOf(" about ", StringComparison.OrdinalIgnoreCase);
        if (aboutIdx <= 0)
        {
            return false;
        }

        string nameToken = StripLeadingArticles(parsedRest[..aboutIdx].Trim());
        string topicToken = parsedRest[(aboutIdx + " about ".Length)..].Trim();
        if (nameToken.Length == 0 || topicToken.Length == 0)
        {
            return false;
        }

        string rawTopicToken = topicToken;
        if (rawRest is not null)
        {
            int rawAboutIdx = rawRest.IndexOf(" about ", StringComparison.OrdinalIgnoreCase);
            if (rawAboutIdx > 0)
            {
                string candidate = rawRest[(rawAboutIdx + " about ".Length)..].TrimStart();
                if (candidate.Length > 0)
                {
                    rawTopicToken = candidate;
                }
            }
        }

        bool wasInAsk = State.PendingAsk is not null;
        if (wasInAsk && State.PendingAsk is Definition currentAsk)
        {
            string? speaker = currentAsk.Json.TryGetProperty("speaker", out JsonElement spk) ? spk.GetString() : null;
            if (speaker is not null && MatchesActorName(nameToken, speaker, speaker))
            {
                runner.Asking.AskTopic(rawTopicToken, dice, facts, parsedKeyword: topicToken, verb: verb);
                return true;
            }
        }

        IReadOnlyList<ActiveActor> areaActors = runner.Actors.InArea();
        double contX = State.X + 0.5;
        double contY = State.Y + 0.5;
        bool continuous = ContinuousWorldDomain.IsActive(State);
        double continuousReach = 2.75;
        if (continuous && ContinuousWorldDomain.Find(State.Domains) is ContinuousPoseState contPose)
        {
            contX = contPose.X;
            contY = contPose.Y;
            ContinuousAreaConfig contCfg = ContinuousAreaConfig.Read(State.Area);
            continuousReach = Math.Max((contCfg.Reticle ?? ContinuousReticleConfig.Default).Reach, 2.75);
        }

        bool IsActorInTalkReach(ActiveActor actor)
        {
            if (Math.Max(Math.Abs(actor.X - State.X), Math.Abs(actor.Y - State.Y)) <= 2)
            {
                return true;
            }

            if (continuous)
            {
                double dx = (actor.X + 0.5) - contX;
                double dy = (actor.Y + 0.5) - contY;
                return (dx * dx) + (dy * dy) <= continuousReach * continuousReach;
            }

            return false;
        }

        ActiveActor? target = areaActors
            .Where(actor => IsActorInTalkReach(actor) && MatchesActorName(nameToken, actor.ShortName, actor.Name))
            .OrderBy(actor => Math.Pow((actor.X + 0.5) - contX, 2) + Math.Pow((actor.Y + 0.5) - contY, 2))
            .FirstOrDefault();
        if (target is null)
        {
            ActiveActor? distant = areaActors.FirstOrDefault(actor => MatchesActorName(nameToken, actor.ShortName, actor.Name));
            if (distant is not null)
            {
                facts.Add(new RefusedFact($"{distant.Name} is too far away; move closer to talk."));
                return true;
            }

            if (wasInAsk)
            {
                return false;
            }

            facts.Add(new RefusedFact($"there is no one named '{nameToken}' nearby."));
            return true;
        }

        if (target.Event is null)
        {
            facts.Add(new RefusedFact($"{target.Name} has nothing to say."));
            return true;
        }

        State.PendingAsk = null;
        State.DiscoveredAskKeywords.Clear();
        int deltaX = target.X - State.X;
        int deltaY = target.Y - State.Y;
        if (deltaX != 0 || deltaY != 0)
        {
            State.Facing = Math.Abs(deltaX) >= Math.Abs(deltaY)
                ? (deltaX > 0 ? Facing.East : Facing.West)
                : (deltaY > 0 ? Facing.South : Facing.North);
        }

        // Open the character's conversation quietly (preserving any greeting text if not already asked),
        // then immediately answer the requested topic.
        List<PlayFact> openFacts = [];
        runner.Chain.Run(target.Event, dice, openFacts);

        if (State.PendingAsk is null)
        {
            facts.AddRange(openFacts);
            return true;
        }

        Definition openedAsk = State.PendingAsk;
        runner.Asking.AskTopic(rawTopicToken, dice, facts, parsedKeyword: topicToken, verb: verb);

        // One-shot `ask <name> about <topic>` from exploration should not trap the player in a modal ask prompt,
        // unless the topic itself handed off to a menu, shop, combat, or a different ask prompt.
        if (!wasInAsk && State.PendingAsk == openedAsk)
        {
            State.PendingAsk = null;
            State.DiscoveredAskKeywords.Clear();
        }

        return true;
    }

    internal static (ActiveActor Actor, Facing Direction)? FindMatchingAdjacentActor(
        IReadOnlyList<(ActiveActor Actor, Facing Direction)> adjacent,
        string token)
    {
        foreach ((ActiveActor actor, Facing dir) in adjacent)
        {
            if (string.Equals(actor.Id, token, StringComparison.OrdinalIgnoreCase)
                || string.Equals(actor.ShortName, token, StringComparison.OrdinalIgnoreCase)
                || string.Equals(actor.Name, token, StringComparison.OrdinalIgnoreCase))
            {
                return (actor, dir);
            }
        }

        foreach ((ActiveActor actor, Facing dir) in adjacent)
        {
            if (MatchesActorName(token, actor.ShortName, actor.Name))
            {
                return (actor, dir);
            }
        }

        return null;
    }

    internal static bool MatchesActorName(string token, string id, string name)
    {
        string normToken = NormalizeNoun(token);
        if (normToken.Length == 0)
        {
            return false;
        }

        string normId = NormalizeNoun(id);
        string normName = NormalizeNoun(name);
        if (string.Equals(normId, normToken, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normName, normToken, StringComparison.OrdinalIgnoreCase)
            || normName.StartsWith(normToken, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string word in normName.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(word, normToken, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Attempts to parse and execute a natural verb-noun command against active
    /// <c>area.objects</c> entries in reach. Returns <see langword="true"/> when the
    /// command was handled (executed or emitted an object-specific refusal).
    /// </summary>
    internal bool HasExplicitCastRule(string rawCommand)
    {
        if (runner.IsAwaitingInput() || State.Party.Count == 0 || runner.Grid.IsDarkAtParty())
        {
            return false;
        }

        if (ParseVerbCommand(rawCommand) is not { Verb: "cast" } parsed)
        {
            return false;
        }

        List<AreaObjectEntry> reachable = ActiveObjectsInArea(State.Area, reachableOnly: true);
        if (FindMatchingObject(reachable, parsed) is not AreaObjectEntry matched
            || !matched.Json.TryGetProperty("verbs", out JsonElement verbs))
        {
            return false;
        }

        int idx = 0;
        foreach (JsonElement rule in verbs.EnumerateArray())
        {
            string rulePath = $"$.objects[{matched.Index}].verbs[{idx}]";
            if (IsVerbRuleActive(State.Area, matched, idx, rule, rulePath) && RuleMatchesVerb(rule, "cast"))
            {
                return true;
            }

            idx++;
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="rawCommand"/> targets an active
    /// area object in the current area (reachable or distant) that declares a matching verb
    /// or alias, without mutating state or drawing dice. Used so unqualified <c>view &lt;name&gt;</c>
    /// preserves existing area-object aliases like <c>view mirror</c> even when a module also
    /// registers <c>project("mirror", ...)</c>.
    /// </summary>
    internal bool MatchesVerbNounTarget(string rawCommand)
    {
        if (State.Party.Count == 0 || runner.Grid.IsDarkAtParty())
        {
            return false;
        }

        if (ParseVerbCommand(rawCommand) is not ParsedVerbCommand parsed)
        {
            return false;
        }

        List<AreaObjectEntry> allActive = ActiveObjectsInArea(State.Area, reachableOnly: false);
        AreaObjectEntry? matched = FindMatchingObject(allActive, parsed);
        if (matched is null)
        {
            return false;
        }

        if (parsed.Verb == "look" || InteractionEngine.ObjectSupportsVerb(runner, matched.Id, parsed.Verb))
        {
            return true;
        }

        if (matched.Json.TryGetProperty("verbs", out JsonElement verbs))
        {
            foreach (JsonElement rule in verbs.EnumerateArray())
            {
                if (RuleMatchesVerb(rule, parsed.Verb))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal bool TryExecuteVerbNoun(string rawCommand, DiceRoller dice, List<PlayFact> facts, bool reportNearMiss)
    {
        if (runner.IsAwaitingInput() || State.Party.Count == 0 || runner.Grid.IsDarkAtParty())
        {
            return false;
        }

        if (ParseVerbCommand(rawCommand) is not ParsedVerbCommand parsed)
        {
            return false;
        }

        List<AreaObjectEntry> reachable = ActiveObjectsInArea(State.Area, reachableOnly: true);
        AreaObjectEntry? matched = FindMatchingObject(reachable, parsed);
        if (matched is null)
        {
            if (!reportNearMiss)
            {
                return false;
            }

            List<AreaObjectEntry> allActive = ActiveObjectsInArea(State.Area, reachableOnly: false);
            AreaObjectEntry? distant = FindMatchingObject(allActive, parsed);
            if (distant is not null)
            {
                int manhattan = Math.Abs(distant.X - State.X) + Math.Abs(distant.Y - State.Y);
                bool verbSupported = parsed.Verb == "look"
                    || ScoreVerbAffinity(distant, parsed) > 0
                    || InteractionEngine.ObjectSupportsVerb(runner, distant.Id, parsed.Verb);
                if (manhattan <= 1 && !verbSupported)
                {
                    List<ActiveObjectVerb> availableVerbs = ActiveVerbsOf(distant);
                    string choices = availableVerbs.Count > 0
                        ? $" Try: {string.Join(", ", availableVerbs.Select(v => v.Command).Distinct())}."
                        : "";
                    facts.Add(new RefusedFact($"you can't {parsed.Verb} {distant.Name}.{choices}"));
                    return true;
                }

                facts.Add(new RefusedFact($"{distant.Name} is too far away; move closer first."));
                return true;
            }

            return false;
        }

        if (matched.Direction is Facing objDir)
        {
            State.Facing = objDir;
        }

        ExecuteObjectVerb(matched, parsed, dice, facts);
        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="rawCommand"/> is a valid
    /// <c>give &lt;item&gt; to &lt;obj&gt;</c> phrase targeting an active object in reach,
    /// allowing an open <c>ask</c> conversation to close smoothly instead of blocking hand-ins.
    /// </summary>
    internal bool CanAutoCloseAskForGive(string rawCommand)
    {
        if (State.Party.Count == 0 || runner.Grid.IsDarkAtParty())
        {
            return false;
        }

        if (ParseVerbCommand(rawCommand) is not ParsedVerbCommand { Verb: "give" } parsed)
        {
            return false;
        }

        List<AreaObjectEntry> reachable = ActiveObjectsInArea(State.Area, reachableOnly: true);
        return FindMatchingObject(reachable, parsed) is not null;
    }

    internal ParsedVerbCommand? ParseVerbCommand(string rawCommand)
    {
        string trimmed = rawCommand.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        string[] words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2)
        {
            return null;
        }

        string rawVerb = words[0].ToLowerInvariant();

        // 1. look at <obj> / examine <obj>
        if (rawVerb is "look" or "examine" or "inspect")
        {
            int start = rawVerb == "look" && words.Length >= 3 && words[1].Equals("at", StringComparison.OrdinalIgnoreCase)
                ? 2
                : 1;
            string objToken = StripLeadingArticles(string.Join(" ", words[start..]));
            return objToken.Length > 0 ? new ParsedVerbCommand("look", objToken, null, null, null) : null;
        }

        // 2. cast [member] <spell> at|on <obj>
        if (rawVerb == "cast")
        {
            int prepIdx = FindPrepositionIndex(words, 2, "at", "on");
            if (prepIdx < 0 || prepIdx + 1 >= words.Length)
            {
                return null;
            }

            int spellStart = 1;
            int? member = null;
            if (prepIdx >= 3 && CampaignRunner.TryResolveMemberToken(State.Party, words[1], out int parsedMember))
            {
                member = parsedMember;
                spellStart = 2;
            }

            string spellToken = string.Join(" ", words[spellStart..prepIdx]).Trim();
            string objToken = StripLeadingArticles(string.Join(" ", words[(prepIdx + 1)..]));
            return spellToken.Length > 0 && objToken.Length > 0
                ? new ParsedVerbCommand("cast", objToken, null, spellToken, member)
                : null;
        }

        // 3. throw [member] <item> at|on <obj>
        if (rawVerb == "throw")
        {
            int prepIdx = FindPrepositionIndex(words, 2, "at", "on");
            if (prepIdx < 0 || prepIdx + 1 >= words.Length)
            {
                return null;
            }

            int itemStart = 1;
            int? member = null;
            if (prepIdx >= 3 && CampaignRunner.TryResolveMemberToken(State.Party, words[1], out int parsedMember))
            {
                member = parsedMember;
                itemStart = 2;
            }

            string itemToken = StripLeadingArticles(string.Join(" ", words[itemStart..prepIdx]));
            string objToken = StripLeadingArticles(string.Join(" ", words[(prepIdx + 1)..]));
            return itemToken.Length > 0 && objToken.Length > 0
                ? new ParsedVerbCommand("throw", objToken, itemToken, null, member)
                : null;
        }

        // 4. use [member] <item> on|with|at <obj> (or bare `use <obj>` without a preposition)
        if (rawVerb == "use")
        {
            int prepIdx = FindPrepositionIndex(words, 2, "on", "with", "at");
            if (prepIdx >= 0 && prepIdx + 1 < words.Length)
            {
                int itemStart = 1;
                int? member = null;
                if (prepIdx >= 3 && CampaignRunner.TryResolveMemberToken(State.Party, words[1], out int parsedMember))
                {
                    member = parsedMember;
                    itemStart = 2;
                }

                string itemToken = StripLeadingArticles(string.Join(" ", words[itemStart..prepIdx]));
                string objToken = StripLeadingArticles(string.Join(" ", words[(prepIdx + 1)..]));
                return itemToken.Length > 0 && objToken.Length > 0
                    ? new ParsedVerbCommand("use", objToken, itemToken, null, member)
                    : null;
            }
        }

        // 5. give [member] <item> to <obj>
        if (rawVerb == "give")
        {
            int prepIdx = FindPrepositionIndex(words, 2, "to");
            if (prepIdx < 0 || prepIdx + 1 >= words.Length)
            {
                return null;
            }

            int itemStart = 1;
            int? member = null;
            if (prepIdx >= 3 && CampaignRunner.TryResolveMemberToken(State.Party, words[1], out int parsedMember))
            {
                member = parsedMember;
                itemStart = 2;
            }

            string itemToken = StripLeadingArticles(string.Join(" ", words[itemStart..prepIdx]));
            string objToken = StripLeadingArticles(string.Join(" ", words[(prepIdx + 1)..]));
            return itemToken.Length > 0 && objToken.Length > 0
                ? new ParsedVerbCommand("give", objToken, itemToken, null, member)
                : null;
        }

        // 6. get / grab / take <obj>
        string canonicalVerb = rawVerb is "get" or "grab" ? "take" : rawVerb;

        // 7. General <verb> [filler...] <obj> (for example `climb oak`, `climb up the oak`, `sneak past sentry`)
        int nounStart = 1;
        while (nounStart < words.Length - 1 && ParserFillerWords.Contains(words[nounStart]))
        {
            nounStart++;
        }

        string generalObj = StripLeadingArticles(string.Join(" ", words[nounStart..]));
        return generalObj.Length > 0 ? new ParsedVerbCommand(canonicalVerb, generalObj, null, null, null) : null;
    }

    internal static int FindPrepositionIndex(string[] words, int startIndex, params string[] prepositions)
    {
        for (int i = startIndex; i < words.Length; i++)
        {
            foreach (string prep in prepositions)
            {
                if (words[i].Equals(prep, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    internal static string StripLeadingArticles(string phrase)
    {
        string[] parts = phrase.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int start = 0;
        while (start < parts.Length - 1 && parts[start].ToLowerInvariant() is "the" or "a" or "an")
        {
            start++;
        }

        return string.Join(" ", parts[start..]);
    }

    internal static string NormalizeNoun(string text)
    {
        System.Text.StringBuilder sb = new(text.Length);
        bool prevSpace = true;
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                prevSpace = false;
            }
            else if (c is '\'' or '’')
            {
                continue;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    internal AreaObjectEntry? FindMatchingObject(IReadOnlyList<AreaObjectEntry> objects, ParsedVerbCommand parsed)
    {
        string token = NormalizeNoun(parsed.ObjectToken);
        if (token.Length == 0)
        {
            return null;
        }

        AreaObjectEntry? best = null;
        int bestScore = 0;
        double bestDistSq = double.MaxValue;
        (double partyX, double partyY) = ContinuousWorldDomain.IsActive(State)
            ? (ContinuousWorldDomain.StateOf(State.Domains).X, ContinuousWorldDomain.StateOf(State.Domains).Y)
            : (State.X + 0.5, State.Y + 0.5);
        foreach (AreaObjectEntry entry in objects)
        {
            int nounScore = ScoreObjectMatch(entry, token);
            if (nounScore <= 0)
            {
                continue;
            }

            int score = nounScore + ScoreVerbAffinity(entry, parsed);
            double dx = (entry.X + 0.5) - partyX;
            double dy = (entry.Y + 0.5) - partyY;
            double distSq = (dx * dx) + (dy * dy);
            if (score > bestScore || (score == bestScore && distSq < bestDistSq - 1e-6))
            {
                bestScore = score;
                bestDistSq = distSq;
                best = entry;
            }
        }

        return best;
    }

    internal int ScoreVerbAffinity(AreaObjectEntry entry, ParsedVerbCommand parsed)
    {
        if (parsed.Verb == "look" || !entry.Json.TryGetProperty("verbs", out JsonElement verbs))
        {
            return 0;
        }

        int bonus = 0;
        int idx = 0;
        foreach (JsonElement rule in verbs.EnumerateArray())
        {
            string rulePath = $"$.objects[{entry.Index}].verbs[{idx}]";
            if (IsVerbRuleActive(State.Area, entry, idx, rule, rulePath) && RuleMatchesVerb(rule, parsed.Verb))
            {
                bonus = Math.Max(bonus, 50);
                if (parsed.ItemToken is not null && rule.TryGetProperty("requires_item", out _))
                {
                    Definition item = Rules.Reference(State.Area, $"{rulePath}.requires_item");
                    if (MatchesDefinitionToken(parsed.ItemToken, item))
                    {
                        return 100;
                    }
                }

                if (parsed.SpellToken is not null && rule.TryGetProperty("requires_spell", out _))
                {
                    Definition spell = Rules.Reference(State.Area, $"{rulePath}.requires_spell");
                    if (MatchesDefinitionToken(parsed.SpellToken, spell))
                    {
                        return 100;
                    }
                }
            }

            idx++;
        }

        return bonus;
    }

    internal static int ScoreObjectMatch(AreaObjectEntry entry, string normalizedToken)
    {
        if (string.Equals(NormalizeNoun(entry.Id), normalizedToken, StringComparison.OrdinalIgnoreCase))
        {
            return 100;
        }

        string normName = NormalizeNoun(entry.Name);
        if (string.Equals(normName, normalizedToken, StringComparison.OrdinalIgnoreCase))
        {
            return 95;
        }

        int best = 0;
        if (entry.Json.TryGetProperty("aliases", out JsonElement aliases))
        {
            foreach (JsonElement aliasEl in aliases.EnumerateArray())
            {
                string normAlias = NormalizeNoun(aliasEl.GetString()!);
                if (string.Equals(normAlias, normalizedToken, StringComparison.OrdinalIgnoreCase))
                {
                    return 90;
                }

                if (normAlias.Length > 0 && ContainsWholePhrase(normAlias, normalizedToken))
                {
                    best = Math.Max(best, 65);
                }
            }
        }

        if (ContainsWholePhrase(normName, normalizedToken))
        {
            best = Math.Max(best, 70);
        }

        if (entry.DynamicKind is string dynKind && string.Equals(NormalizeNoun(dynKind), normalizedToken, StringComparison.OrdinalIgnoreCase))
        {
            best = Math.Max(best, 85);
        }

        return best;
    }

    internal void ExecuteObjectVerb(AreaObjectEntry entry, ParsedVerbCommand parsed, DiceRoller dice, List<PlayFact> facts)
    {
        BoardObject? boardObj = runner.Board.Find(State.Area, entry.Id);
        string kind = boardObj?.Kind
            ?? (entry.Json.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String ? kindEl.GetString()! : "");
        IReadOnlyList<string> tags = boardObj?.Tags
            ?? (entry.Json.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array
                ? tagsEl.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
                : []);
        IReadOnlyDictionary<string, string> objState = boardObj?.State ?? new Dictionary<string, string>(StringComparer.Ordinal);
        Sdk.AreaObjectVerbQuery verbQuery = new(
            State.Area.QualifiedId,
            entry.Id,
            entry.Name,
            kind,
            tags,
            entry.X,
            entry.Y,
            parsed.Verb,
            parsed.ItemToken,
            parsed.SpellToken,
            objState);
        CampaignContext context = runner.Context(dice, facts);

        // Behaviors attached to this very object answer first, in attachment order, so two
        // unrelated behavior modules on different objects never contend for a module-wide hook.
        if (context.Scripts?.DispatchBehaviorVerb(
                context,
                BoardObjects.BehaviorOwnerKey(State.Area.QualifiedId, entry.Id),
                Sdk.RpgHooks.AreaObjectVerb.ScriptFieldsOf(verbQuery)) == true)
        {
            return;
        }

        bool hookClaimed = context.TryAsk(
            Sdk.RpgHooks.AreaObjectVerb,
            verbQuery,
            out Sdk.AreaObjectVerbAnswer? hookAnswer);
        if (hookAnswer?.Handled == true || (hookClaimed && hookAnswer is null))
        {
            return;
        }

        List<(int RuleIndex, JsonElement Rule, string Path)> verbMatches = [];
        if (entry.Json.TryGetProperty("verbs", out JsonElement verbs))
        {
            int idx = 0;
            foreach (JsonElement rule in verbs.EnumerateArray())
            {
                string rulePath = $"$.objects[{entry.Index}].verbs[{idx}]";
                if (IsVerbRuleActive(State.Area, entry, idx, rule, rulePath) && RuleMatchesVerb(rule, parsed.Verb))
                {
                    verbMatches.Add((idx, rule, rulePath));
                }

                idx++;
            }
        }

        if (verbMatches.Count == 0)
        {
            if (parsed.Verb == "look")
            {
                if (entry.Json.TryGetProperty("description", out JsonElement descEl) && !string.IsNullOrWhiteSpace(descEl.GetString()))
                {
                    facts.Add(new TextFact(descEl.GetString()!));
                    return;
                }

                List<ActiveObjectVerb> active = ActiveVerbsOf(entry);
                string held = boardObj?.Attached == true ? " (held)" : "";
                string hint = active.Any(v => v.Verb != "look")
                    ? $" You can: {string.Join(", ", active.Select(v => v.Verb).Distinct())}."
                    : "";
                facts.Add(new TextFact($"{entry.Name}{held}.{hint}"));
                return;
            }

            List<ActiveObjectVerb> availableVerbs = ActiveVerbsOf(entry);
            string choices = availableVerbs.Count > 0
                ? $" Try: {string.Join(", ", availableVerbs.Select(v => v.Command).Distinct())}."
                : "";
            string actionPhrase = parsed.Verb switch
            {
                "give" when parsed.ItemToken is not null => $"give '{parsed.ItemToken}' to {entry.Name}",
                "throw" when parsed.ItemToken is not null => $"throw '{parsed.ItemToken}' at {entry.Name}",
                "use" when parsed.ItemToken is not null => $"use '{parsed.ItemToken}' on {entry.Name}",
                "cast" when parsed.SpellToken is not null => $"cast '{parsed.SpellToken}' at {entry.Name}",
                _ => $"{parsed.Verb} {entry.Name}",
            };
            facts.Add(new RefusedFact($"you can't {actionPhrase}.{choices}"));
            return;
        }

        // Disambiguate when multiple rules share the same verb (for example two `cast` or `use` rules).
        (int RuleIndex, JsonElement Rule, string Path)? chosen = ChooseBestVerbRule(verbMatches, parsed, out string? mismatchReason);
        if (chosen is not (int ruleIndex, JsonElement selectedRule, string selectedPath))
        {
            facts.Add(new RefusedFact(mismatchReason ?? $"that doesn't work on {entry.Name}."));
            return;
        }

        // 1. Validate required item presence BEFORE committing any spell costs or skill practice.
        Definition? requiredItem = selectedRule.TryGetProperty("requires_item", out _)
            ? Rules.Reference(State.Area, $"{selectedPath}.requires_item")
            : null;
        if (requiredItem is not null && !State.CarriedItems.Contains(requiredItem))
        {
            string missing = selectedRule.TryGetProperty("missing_item_text", out JsonElement missEl)
                ? missEl.GetString()!
                : $"you need {requiredItem.Name} to do that.";
            facts.Add(new RefusedFact(missing));
            return;
        }

        // 2. Optional spell requirement & casting (checks known/prepared/anti-magic/cost, pays cost, practices spell.skill).
        if (selectedRule.TryGetProperty("requires_spell", out _))
        {
            Definition spell = Rules.Reference(State.Area, $"{selectedPath}.requires_spell");
            if (!TryCastObjectSpell(spell, parsed.Member, entry.Name, dice, facts))
            {
                return;
            }
        }

        // 3. Consume required item only after both item presence and spell eligibility succeeded.
        if (requiredItem is not null && selectedRule.TryGetProperty("consume_item", out JsonElement consumeEl) && consumeEl.GetBoolean())
        {
            runner.Items.Holdings().First(h => h.Item == requiredItem).Take();
            facts.Add(new ItemsFact(Given: false, requiredItem, 1));
        }

        // 3. Emit optional top-level text.
        if (selectedRule.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrWhiteSpace(textEl.GetString()))
        {
            facts.Add(new TextFact(textEl.GetString()!));
        }

        bool once = selectedRule.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean();
        string firedKey = ObjectVerbFiredKey(State.Area, entry.Id, ruleIndex);

        // 4. Optional skill/stat check (with practice-based skill progression).
        if (selectedRule.TryGetProperty("check", out _))
        {
            Definition check = Rules.Reference(State.Area, $"{selectedPath}.check");
            (int memberNumber, Character actor) = SelectActorForObjectCheck(check, parsed.Member);
            Evaluator evaluator = new(Rules, dice);
            int before = dice.Rolls.Count;
            CheckResult result = CampaignRunner.Located(check, "$", () => evaluator.Check(check, actor.ToCreature(), null));
            facts.Add(new SceneCheckFact(memberNumber, actor.Name, check.Name, result)
            {
                Rolls = dice.Rolls.Skip(before).ToList(),
            });
            if (check.Json.TryGetProperty("skill", out JsonElement skillEl))
            {
                runner.PartyStatus.RecordSkillPractice(actor, skillEl.GetString()!, result.Success, dice, facts);
            }

            if (result.Success)
            {
                if (once)
                {
                    State.Fired.Add(firedKey);
                }

                if (selectedRule.TryGetProperty("on_success", out JsonElement onSuccess))
                {
                    ApplyObjectOutcome(onSuccess, $"{selectedPath}.on_success", dice, facts);
                }
            }
            else if (selectedRule.TryGetProperty("on_failure", out JsonElement onFailure))
            {
                ApplyObjectOutcome(onFailure, $"{selectedPath}.on_failure", dice, facts);
            }

            return;
        }

        // 5. Direct outcome (no check).
        if (once)
        {
            State.Fired.Add(firedKey);
        }

        ApplyObjectOutcome(selectedRule, selectedPath, dice, facts, skipText: true);
    }

    internal static bool RuleMatchesVerb(JsonElement rule, string verb)
    {
        string ruleVerb = rule.GetProperty("verb").GetString()!.Trim().ToLowerInvariant();
        if (string.Equals(ruleVerb, verb, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (rule.TryGetProperty("aliases", out JsonElement aliases))
        {
            foreach (JsonElement alias in aliases.EnumerateArray())
            {
                if (string.Equals(alias.GetString()!.Trim(), verb, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal (int RuleIndex, JsonElement Rule, string Path)? ChooseBestVerbRule(
        List<(int RuleIndex, JsonElement Rule, string Path)> candidates,
        ParsedVerbCommand parsed,
        out string? mismatchReason)
    {
        mismatchReason = null;

        if (parsed.SpellToken is not null)
        {
            foreach (var candidate in candidates)
            {
                if (candidate.Rule.TryGetProperty("requires_spell", out _))
                {
                    Definition spell = Rules.Reference(State.Area, $"{candidate.Path}.requires_spell");
                    if (MatchesDefinitionToken(parsed.SpellToken, spell))
                    {
                        return candidate;
                    }
                }
            }

            // Fall back to a cast rule without requires_spell, if one exists.
            foreach (var candidate in candidates)
            {
                if (!candidate.Rule.TryGetProperty("requires_spell", out _))
                {
                    return candidate;
                }
            }

            mismatchReason = $"casting '{parsed.SpellToken}' has no effect there.";
            return null;
        }

        if (parsed.ItemToken is not null)
        {
            foreach (var candidate in candidates)
            {
                if (candidate.Rule.TryGetProperty("requires_item", out _))
                {
                    Definition item = Rules.Reference(State.Area, $"{candidate.Path}.requires_item");
                    if (MatchesDefinitionToken(parsed.ItemToken, item))
                    {
                        return candidate;
                    }
                }
            }

            foreach (var candidate in candidates)
            {
                if (!candidate.Rule.TryGetProperty("requires_item", out _))
                {
                    return candidate;
                }
            }

            mismatchReason = $"using '{parsed.ItemToken}' has no effect there.";
            return null;
        }

        // No item or spell token supplied: prefer a rule with no extra requirement, else first rule
        // (which will cleanly emit its missing_item_text or spell check).
        foreach (var candidate in candidates)
        {
            if (!candidate.Rule.TryGetProperty("requires_item", out _) && !candidate.Rule.TryGetProperty("requires_spell", out _))
            {
                return candidate;
            }
        }

        return candidates[0];
    }

    internal static bool MatchesDefinitionToken(string rawToken, Definition def)
    {
        string token = NormalizeNoun(rawToken);
        if (token.Length == 0)
        {
            return false;
        }

        string normId = NormalizeNoun(def.Id);
        string normName = NormalizeNoun(def.Name);
        return string.Equals(normId, token, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normName, token, StringComparison.OrdinalIgnoreCase)
            || ContainsWholePhrase(normName, token);
    }

    internal bool TryCastObjectSpell(Definition spell, int? requestedMember, string targetName, DiceRoller dice, List<PlayFact> facts)
    {
        if (runner.Grid.IsAntiMagicAtParty())
        {
            facts.Add(new RefusedFact("magic fails here: this place is an anti-magic zone."));
            return false;
        }

        Character? caster = null;
        int memberNumber = 0;
        if (requestedMember is int chosen)
        {
            if (!runner.Equipment.TryPartyMember(chosen, "cast", out Character explicitCaster, facts))
            {
                return false;
            }

            caster = explicitCaster;
            memberNumber = chosen;
        }
        else
        {
            for (int i = 0; i < State.Party.Count; i++)
            {
                if (SpellAccess.HasSpell(Rules, State, State.Party[i], spell))
                {
                    caster = State.Party[i];
                    memberNumber = i + 1;
                    break;
                }
            }

            if (caster is null)
            {
                facts.Add(new RefusedFact($"no one in the party knows {spell.Name}."));
                return false;
            }
        }

        if (!SpellAccess.HasSpell(Rules, State, caster, spell))
        {
            facts.Add(new RefusedFact(SpellAccess.RulesetUsesSpellbooks(Rules)
                ? $"{caster.Name} does not have {spell.Name} in a spellbook."
                : $"{caster.Name} does not know {spell.Name}."));
            return false;
        }

        if (SpellAccess.LevelProblem(Rules, caster, spell) is string levelReason)
        {
            facts.Add(new RefusedFact(levelReason));
            return false;
        }

        bool needsPreparing = CharacterRules.NeedsPreparing(Rules, caster, spell);
        List<Definition> preparedLeft = needsPreparing ? CharacterRules.PreparedLeft(Rules, caster) : [];
        if (needsPreparing && !preparedLeft.Contains(spell))
        {
            facts.Add(new RefusedFact($"{caster.Name} has no prepared copy of {spell.Name} left."));
            return false;
        }

        if (!SpellItemCosts.CanPay(Rules, State, caster, spell, out string? itemReason))
        {
            facts.Add(new RefusedFact(itemReason!));
            return false;
        }

        Creature casterCreature = caster.ToLiveCreature();
        Evaluator evaluator = new(Rules, dice);
        List<(Definition Track, decimal Amount)> prices = [];
        if (spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            foreach (JsonProperty entry in cost.EnumerateObject())
            {
                Definition track = Rules.Reference(spell, $"$.cost.{entry.Name}");
                decimal amount = CampaignRunner.Located(spell, $"$.cost.{entry.Name}", () => Math.Max(0, evaluator.Evaluate(
                    Rules.Expression(spell, $"$.cost.{entry.Name}"), new Scope(casterCreature, null)).Number));
                decimal left = evaluator.TrackCurrent(casterCreature, track);
                if (left < amount)
                {
                    facts.Add(new RefusedFact($"{caster.Name} lacks enough {track.Name.ToLowerInvariant()} to cast {spell.Name} ({left} left, needs {amount})."));
                    return false;
                }

                prices.Add((track, amount));
            }
        }

        List<(Definition Track, decimal Amount, decimal Left)> spent = [];
        foreach ((Definition track, decimal amount) in prices)
        {
            if (amount <= 0)
            {
                continue;
            }

            decimal current = evaluator.TrackCurrent(casterCreature, track);
            decimal next = current - amount;
            casterCreature.Track(track.Id).Current = next;
            spent.Add((track, amount, next));
        }

        if (needsPreparing)
        {
            preparedLeft.Remove(spell);
            caster.Prepared = preparedLeft;
        }

        SpellItemCosts.Spend(Rules, State, caster, spell);

        facts.Add(new SpellCastFact(memberNumber, caster.Name, spell, null, targetName, spent));
        runner.PartyStatus.RecordSpellSkillPractice(caster, spell, dice, facts);
        return true;
    }

    internal (int MemberNumber, Character Actor) SelectActorForObjectCheck(Definition check, int? requestedMember)
    {
        if (requestedMember is int chosen && chosen >= 1 && chosen <= State.Party.Count)
        {
            return (chosen, State.Party[chosen - 1]);
        }

        if (State.Party.Count == 1)
        {
            return (1, State.Party[0]);
        }

        // In a multi-member party, pick the member with the highest relevant skill (if the check names one).
        if (check.Json.TryGetProperty("skill", out JsonElement skillEl))
        {
            string skill = skillEl.GetString()!;
            Evaluator evaluator = new(Rules, null);
            int bestIndex = 0;
            decimal bestScore = decimal.MinValue;
            for (int i = 0; i < State.Party.Count; i++)
            {
                decimal score = evaluator.Stat(State.Party[i].ToCreature(), skill).Number;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = i;
                }
            }

            return (bestIndex + 1, State.Party[bestIndex]);
        }

        return (1, State.Party[0]);
    }

    internal void ApplyObjectOutcome(JsonElement container, string path, DiceRoller dice, List<PlayFact> facts, bool skipText = false)
    {
        if (!skipText && container.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrWhiteSpace(textEl.GetString()))
        {
            facts.Add(new TextFact(textEl.GetString()!));
        }

        if (container.TryGetProperty("set", out JsonElement setMap))
        {
            foreach (JsonProperty prop in setMap.EnumerateObject())
            {
                string valuePath = $"{path}.set.{prop.Name}";
                Definition variable = Rules.Reference(State.Area, valuePath);
                Value value = runner.Evaluate(State.Area, valuePath, dice);
                bool areaScoped = variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area";
                if (areaScoped)
                {
                    State.ValuesFor(State.Area)[variable.Id] = value;
                }
                else
                {
                    State.Variables[variable.Id] = value;
                }

                facts.Add(new VariableFact(variable.Id, value));
            }
        }

        if (container.TryGetProperty("open", out JsonElement doorEl))
        {
            runner.Doors.OpenByEvent(State.Area, doorEl.GetString()!, facts);
        }

        if (container.TryGetProperty("open_cells", out JsonElement openCells))
        {
            foreach (JsonElement cell in openCells.EnumerateArray())
            {
                runner.Puzzles.OpenCellOverride(State.Area, cell[0].GetInt32(), cell[1].GetInt32(), dice, facts);
            }
        }

        if (container.TryGetProperty("close_cells", out JsonElement closeCells))
        {
            foreach (JsonElement cell in closeCells.EnumerateArray())
            {
                runner.Puzzles.CloseCellOverride(State.Area, cell[0].GetInt32(), cell[1].GetInt32());
            }
        }

        if (container.TryGetProperty("set_walls", out JsonElement setWalls))
        {
            runner.Puzzles.ApplyEdgeRewrites(State.Area, setWalls, State.Area, $"{path}.set_walls", dice, facts);
        }

        if (container.TryGetProperty("set_tiles", out JsonElement setTiles))
        {
            runner.Puzzles.ApplyTileRewrites(State.Area, setTiles, State.Area, $"{path}.set_tiles");
        }

        if (container.TryGetProperty("give", out _))
        {
            Definition item = Rules.Reference(State.Area, $"{path}.give");
            int count = container.TryGetProperty("give_count", out JsonElement countEl) ? Math.Max(1, countEl.GetInt32()) : 1;
            for (int i = 0; i < count; i++)
            {
                runner.Packs.Stow(State, ItemCopy.Default(item));
            }

            facts.Add(new ItemsFact(Given: true, item, count));
        }

        if (container.TryGetProperty("take", out _))
        {
            Definition item = Rules.Reference(State.Area, $"{path}.take");
            if (runner.Items.Holdings().FirstOrDefault(h => h.Item == item) is Held held)
            {
                held.Take();
                facts.Add(new ItemsFact(Given: false, item, 1));
            }
        }

        if (container.TryGetProperty("event", out _))
        {
            runner.Chain.Run(Rules.Reference(State.Area, $"{path}.event"), dice, facts);
        }
    }
    internal static bool ContainsWholePhrase(string text, string phrase)
    {
        int start = 0;
        while ((start = text.IndexOf(phrase, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = start == 0 || !char.IsLetterOrDigit(text[start - 1]);
            int end = start + phrase.Length;
            bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            start = end;
        }

        return false;
    }
}
