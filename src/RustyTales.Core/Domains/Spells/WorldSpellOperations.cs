using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

internal enum WorldTargetKind
{
    None,
    Object,
    Door,
    Actor,
    Item,
    Direction,
    Argument,
}

internal sealed record WorldSpellTarget(
    WorldTargetKind Kind,
    string Label,
    string? Key = null,
    int X = 0,
    int Y = 0,
    int Index = -1,
    JsonElement Descriptor = default,
    AreaEdge? DoorEdge = null,
    Facing? DoorDirection = null,
    Items.Held? HeldItem = null);

/// <summary>
/// Generic world/object/door/trap/actor/item operations usable from field spells, events, and items (#11687).
/// </summary>
internal static class WorldSpellOperations
{
    public static bool IsWorldTargetKind(string targetKind) =>
        targetKind is "object" or "door" or "actor" or "item" or "world";

    public static bool TryResolveTarget(
        CampaignRunner runner,
        Definition spell,
        string targetKind,
        string? targetToken,
        Character caster,
        int member,
        int range,
        bool requiresLos,
        out WorldSpellTarget target,
        out string refusal)
    {
        target = new WorldSpellTarget(WorldTargetKind.None, "");
        refusal = "";
        CampaignState state = runner.State;
        string? token = string.IsNullOrWhiteSpace(targetToken) ? null : targetToken.Trim();
        bool allowsConcealed = SpellHasRevealVisibility(spell);

        if (targetKind == "item")
        {
            return TryResolveItemTarget(runner, caster, token, out target, out refusal);
        }

        if (targetKind == "door")
        {
            return TryResolveDoorTarget(runner, token, range, requiresLos, out target, out refusal);
        }

        if (targetKind == "object")
        {
            return TryResolveObjectTarget(runner, token, range, requiresLos, allowsConcealed, out target, out refusal);
        }

        if (targetKind == "actor")
        {
            return TryResolveActorTarget(runner, token, range, requiresLos, out target, out refusal);
        }

        // targetKind == "world": try matching in order (door, object, actor, item), or None if no token given.
        if (token is null)
        {
            if (TryResolveDoorTarget(runner, null, range, requiresLos, out target, out _))
            {
                return true;
            }

            if (TryResolveObjectTarget(runner, null, range, requiresLos, allowsConcealed, out target, out _))
            {
                return true;
            }

            if (TryResolveActorTarget(runner, null, range, requiresLos, out target, out _))
            {
                return true;
            }

            target = new WorldSpellTarget(WorldTargetKind.None, state.Area.Name, X: state.X, Y: state.Y);
            return true;
        }

        if (TryResolveObjectTarget(runner, token, range, requiresLos, allowsConcealed, out target, out string objRefusal))
        {
            return true;
        }

        if (TryResolveDoorTarget(runner, token, range, requiresLos, out target, out string doorRefusal))
        {
            return true;
        }

        if (TryResolveActorTarget(runner, token, range, requiresLos, out target, out string actorRefusal))
        {
            return true;
        }

        if (TryResolveItemTarget(runner, caster, token, out target, out _))
        {
            return true;
        }

        // Prefer a specific range/LOS refusal over a generic "not found".
        refusal = PreferSpecificRefusal(objRefusal, doorRefusal, actorRefusal)
            ?? $"no target matching '{token}' is available here.";
        return false;
    }

    private static string? PreferSpecificRefusal(params string[] reasons)
    {
        foreach (string reason in reasons)
        {
            if (reason.Contains("out of range", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("line of sight", StringComparison.OrdinalIgnoreCase))
            {
                return reason;
            }
        }

        return reasons.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
    }

    private static bool SpellHasRevealVisibility(Definition spell)
    {
        if (!spell.Json.TryGetProperty("field", out JsonElement field)
            || !field.TryGetProperty("operations", out JsonElement ops)
            || ops.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement op in ops.EnumerateArray())
        {
            if (op.TryGetProperty("op", out JsonElement opName)
                && opName.GetString() == "set_object_visibility"
                && op.TryGetProperty("action", out JsonElement actionEl)
                && actionEl.GetString() == "reveal")
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveItemTarget(
        CampaignRunner runner,
        Character caster,
        string? token,
        out WorldSpellTarget target,
        out string refusal)
    {
        target = new WorldSpellTarget(WorldTargetKind.None, "");
        refusal = "";
        List<Items.Held> holdings = runner.Items.Holdings().ToList();
        if (holdings.Count == 0)
        {
            refusal = "the party carries no items to target.";
            return false;
        }

        if (token is null)
        {
            Items.Held first = holdings.FirstOrDefault(h => ReferenceEquals(h.Holder, caster)) ?? holdings[0];
            target = new WorldSpellTarget(WorldTargetKind.Item, first.Copy.DisplayName, HeldItem: first);
            return true;
        }

        Items.Held? matched = holdings.FirstOrDefault(h => ReferenceEquals(h.Holder, caster) && MatchesItemToken(h.Copy, token))
            ?? holdings.FirstOrDefault(h => MatchesItemToken(h.Copy, token));
        if (matched is null)
        {
            refusal = $"no carried item matches '{token}'.";
            return false;
        }

        target = new WorldSpellTarget(WorldTargetKind.Item, matched.Copy.DisplayName, HeldItem: matched);
        return true;
    }

    private static bool MatchesItemToken(ItemCopy copy, string token) =>
        copy.Item.Id.Equals(token, StringComparison.OrdinalIgnoreCase)
        || copy.Item.QualifiedId.Equals(token, StringComparison.OrdinalIgnoreCase)
        || copy.DisplayName.Equals(token, StringComparison.OrdinalIgnoreCase)
        || copy.DisplayName.Contains(token, StringComparison.OrdinalIgnoreCase);

    private static bool TryResolveDoorTarget(
        CampaignRunner runner,
        string? token,
        int range,
        bool requiresLos,
        out WorldSpellTarget target,
        out string refusal)
    {
        target = new WorldSpellTarget(WorldTargetKind.None, "");
        refusal = "";
        CampaignState state = runner.State;
        AreaMap rawMap = runner.Grid.Map(state.Area);
        AreaMap viewMap = runner.Grid.PlayerMap(state.Area);

        // 1. Directional door (e.g. "east" or null facing or "door")
        if (token is null || token.Equals("door", StringComparison.OrdinalIgnoreCase) || Facings.TryParse(token, out _))
        {
            Facing? explicitFacing = token is not null && Facings.TryParse(token, out Facing parsed) ? parsed : null;
            List<Facing> candidates = explicitFacing is Facing f
                ? [f]
                : [state.Facing, Facing.North, Facing.East, Facing.South, Facing.West];

            foreach (Facing dir in candidates.Distinct())
            {
                if (rawMap.EdgeOf(state.X, state.Y, dir) == Edge.Door)
                {
                    AreaEdge edge = new AreaEdge(state.X, state.Y, dir).Canonical;
                    string edgeKey = state.EdgeKey(state.Area, edge);
                    (int index, JsonElement desc) = FindDoorDescriptor(state.Area, edge);
                    string label = desc.ValueKind == JsonValueKind.Object && desc.TryGetProperty("id", out JsonElement idEl)
                        ? idEl.GetString()!
                        : $"door {Facings.Name(dir)}";
                    target = new WorldSpellTarget(WorldTargetKind.Door, label, edgeKey, state.X, state.Y, index, desc, edge, dir);
                    return true;
                }
            }
        }

        // 2. Named door from area.doors[] (supports ranged targeting!)
        if (state.Area.Json.TryGetProperty("doors", out JsonElement doors) && doors.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement descriptor in doors.EnumerateArray())
            {
                string id = descriptor.GetProperty("id").GetString()!;
                bool matches = token is null || id.Equals(token, StringComparison.OrdinalIgnoreCase);
                if (matches)
                {
                    JsonElement at = descriptor.GetProperty("at");
                    int dx = at[0].GetInt32();
                    int dy = at[1].GetInt32();
                    Facings.TryParse(descriptor.GetProperty("facing").GetString()!, out Facing facing);
                    AreaEdge edge = new AreaEdge(dx, dy, facing).Canonical;
                    (int ox, int oy) = StepCell(dx, dy, facing);
                    (int nearX, int nearY, int dist) = NearestEndpoint(state.X, state.Y, dx, dy, ox, oy, rawMap);
                    if (dist > range)
                    {
                        refusal = $"door '{id}' is out of range ({dist} cells away, max {range}).";
                        if (token is not null)
                        {
                            return false;
                        }

                        idx++;
                        continue;
                    }

                    if (requiresLos && !HasGridLos(viewMap, state.X, state.Y, nearX, nearY))
                    {
                        refusal = $"you have no line of sight to door '{id}'.";
                        if (token is not null)
                        {
                            return false;
                        }

                        idx++;
                        continue;
                    }

                    string edgeKey = state.EdgeKey(state.Area, edge);
                    target = new WorldSpellTarget(WorldTargetKind.Door, id, edgeKey, nearX, nearY, idx, descriptor, edge, facing);
                    return true;
                }

                idx++;
            }
        }

        refusal = token is null ? "there is no door within range." : $"there is no door matching '{token}' here.";
        return false;
    }

    private static (int Index, JsonElement Descriptor) FindDoorDescriptor(Definition area, AreaEdge edge)
    {
        if (area.Json.TryGetProperty("doors", out JsonElement doors) && doors.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement descriptor in doors.EnumerateArray())
            {
                JsonElement at = descriptor.GetProperty("at");
                Facings.TryParse(descriptor.GetProperty("facing").GetString()!, out Facing facing);
                if (new AreaEdge(at[0].GetInt32(), at[1].GetInt32(), facing).Canonical == edge)
                {
                    return (index, descriptor);
                }

                index++;
            }
        }

        return (-1, default);
    }

    private static bool TryResolveObjectTarget(
        CampaignRunner runner,
        string? token,
        int range,
        bool requiresLos,
        bool includeConcealed,
        out WorldSpellTarget target,
        out string refusal)
    {
        target = new WorldSpellTarget(WorldTargetKind.None, "");
        refusal = "";
        CampaignState state = runner.State;
        AreaMap viewMap = runner.Grid.PlayerMap(state.Area);
        List<AreaObjects.AreaObjectEntry> all = runner.AreaObjects.ActiveObjectsInArea(state.Area, reachableOnly: false, includeConcealed: includeConcealed);

        List<AreaObjects.AreaObjectEntry> matching = token is null
            ? all
            : all.Where(entry => MatchesObjectToken(entry, token)).ToList();

        if (matching.Count == 0)
        {
            refusal = token is null ? "there is no object here." : $"there is no object matching '{token}' here.";
            return false;
        }

        AreaObjects.AreaObjectEntry closest = matching
            .OrderBy(entry => Chebyshev(state.X, state.Y, entry.X, entry.Y))
            .First();
        int dist = Chebyshev(state.X, state.Y, closest.X, closest.Y);
        if (dist > range)
        {
            refusal = $"{closest.Name} is out of range ({dist} cells away, max {range}).";
            return false;
        }

        if (requiresLos && !HasGridLos(viewMap, state.X, state.Y, closest.X, closest.Y))
        {
            refusal = $"you have no line of sight to {closest.Name}.";
            return false;
        }

        string key = $"{state.Area.QualifiedId}@{closest.Id}";
        target = new WorldSpellTarget(WorldTargetKind.Object, closest.Name, key, closest.X, closest.Y, closest.Index, closest.Json);
        return true;
    }

    private static bool MatchesObjectToken(AreaObjects.AreaObjectEntry entry, string token)
    {
        if (entry.Id.Equals(token, StringComparison.OrdinalIgnoreCase)
            || entry.Name.Equals(token, StringComparison.OrdinalIgnoreCase)
            || entry.Name.Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (entry.Json.TryGetProperty("aliases", out JsonElement aliases) && aliases.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement alias in aliases.EnumerateArray())
            {
                if (alias.GetString()?.Equals(token, StringComparison.OrdinalIgnoreCase) == true)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryResolveActorTarget(
        CampaignRunner runner,
        string? token,
        int range,
        bool requiresLos,
        out WorldSpellTarget target,
        out string refusal)
    {
        target = new WorldSpellTarget(WorldTargetKind.None, "");
        refusal = "";
        CampaignState state = runner.State;
        if (!state.Area.Json.TryGetProperty("actors", out JsonElement actors) || actors.ValueKind != JsonValueKind.Array)
        {
            refusal = "there is no creature to target here.";
            return false;
        }

        AreaMap viewMap = runner.Grid.PlayerMap(state.Area);
        List<(int Index, string Id, string Name, int X, int Y, JsonElement Json)> matching = [];
        int idx = 0;
        foreach (JsonElement actor in actors.EnumerateArray())
        {
            if (actor.TryGetProperty("when", out _) && !runner.IsTrue(state.Area, $"$.actors[{idx}].when"))
            {
                idx++;
                continue;
            }

            string id = actor.GetProperty("id").GetString()!;
            string name = actor.GetProperty("name").GetString()!;
            if (token is null
                || id.Equals(token, StringComparison.OrdinalIgnoreCase)
                || name.Equals(token, StringComparison.OrdinalIgnoreCase)
                || name.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                JsonElement at = actor.GetProperty("at");
                (int ax, int ay) = ActorsDomain.StateOf(state.Domains).PositionOf(state.Area, id, (at[0].GetInt32(), at[1].GetInt32()));
                matching.Add((idx, id, name, ax, ay, actor));
            }

            idx++;
        }

        if (matching.Count == 0)
        {
            refusal = token is null ? "there is no creature to target here." : $"there is no creature matching '{token}' here.";
            return false;
        }

        (int mIdx, string mId, string mName, int mX, int mY, JsonElement mJson) = matching
            .OrderBy(entry => Chebyshev(state.X, state.Y, entry.X, entry.Y))
            .First();
        int dist = Chebyshev(state.X, state.Y, mX, mY);
        if (dist > range)
        {
            refusal = $"{mName} is out of range ({dist} cells away, max {range}).";
            return false;
        }

        if (requiresLos && !HasGridLos(viewMap, state.X, state.Y, mX, mY))
        {
            refusal = $"you have no line of sight to {mName}.";
            return false;
        }

        string key = $"{state.Area.QualifiedId}@{mId}";
        target = new WorldSpellTarget(WorldTargetKind.Actor, mName, key, mX, mY, mIdx, mJson);
        return true;
    }

    public static bool ApplyWorldOperation(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        WorldSpellTarget? worldTarget,
        Character? selfCharacter,
        int? selfMember,
        Creature selfCreature,
        Evaluator evaluator,
        Scope scope,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        string op = operation.GetProperty("op").GetString()!;
        switch (op)
        {
            case "set_lock":
                ApplySetLock(runner, operation, worldTarget, facts);
                return true;
            case "detect_trap":
                ApplyDetectTrap(runner, owner, operation, path, worldTarget, evaluator, scope, facts);
                return true;
            case "set_trap":
                ApplySetTrap(runner, owner, operation, path, worldTarget, evaluator, scope, facts);
                return true;
            case "disarm_trap":
                ApplyDisarmTrap(runner, owner, operation, path, worldTarget, selfCharacter, selfMember, selfCreature, evaluator, dice, facts);
                return true;
            case "set_object_state":
                ApplySetObjectState(runner, owner, operation, path, worldTarget, evaluator, scope, facts);
                return true;
            case "move_object":
                ApplyMoveObject(runner, owner, operation, path, worldTarget, evaluator, scope, facts);
                return true;
            case "set_object_visibility":
                ApplySetObjectVisibility(runner, operation, worldTarget, facts);
                return true;
            case "transfer_item":
                ApplyTransferItem(runner, owner, operation, path, worldTarget, selfCharacter, selfMember, selfCreature, evaluator, scope, dice, facts);
                return true;
            case "copy_item":
                ApplyCopyItem(runner, owner, operation, path, worldTarget, selfCharacter, evaluator, scope, facts);
                return true;
            case "enchant_item":
                ApplyEnchantItem(runner, owner, operation, path, worldTarget, selfCharacter, evaluator, scope, facts);
                return true;
            case "grant_vision":
                ApplyGrantVision(runner, owner, operation, path, evaluator, scope, facts);
                return true;
            case "reveal_area":
                ApplyRevealArea(runner, owner, operation, path, evaluator, scope, facts);
                return true;
            default:
                return false;
        }
    }

    private static void ApplySetLock(CampaignRunner runner, JsonElement operation, WorldSpellTarget? target, List<PlayFact> facts)
    {
        bool locked = operation.GetProperty("locked").GetBoolean();
        if (target is null || target.Key is null || target.Kind is not (WorldTargetKind.Door or WorldTargetKind.Object))
        {
            facts.Add(new RefusedFact("there is no lockable door or object targeted."));
            return;
        }

        FeatureState features = runner.State.Features;
        if (target.Kind == WorldTargetKind.Door)
        {
            if (locked)
            {
                features.OpenedDoors.Remove(target.Key);
                features.UnlockedDoors.Remove(target.Key);
                features.LockedDoors.Add(target.Key);
                facts.Add(new TextFact($"The {target.Label} locks tightly."));
            }
            else
            {
                features.LockedDoors.Remove(target.Key);
                features.UnlockedDoors.Add(target.Key);
                facts.Add(new TextFact($"The lock on {target.Label} clicks open."));
            }

            return;
        }

        WorldObjectState objState = GetOrCreateObjectState(features, target.Key);
        objState.Locked = locked;
        facts.Add(new TextFact(locked ? $"{target.Label} is now locked." : $"{target.Label} unlocks with a click."));
    }

    private static void ApplyDetectTrap(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        WorldSpellTarget? target,
        Evaluator evaluator,
        Scope scope,
        List<PlayFact> facts)
    {
        CampaignState state = runner.State;
        List<string> detected = [];

        if (target is { Kind: WorldTargetKind.Door, Key: string doorKey })
        {
            if (runner.Doors.EffectiveDoorTrap(doorKey, target.Descriptor) is WorldTrapState trap && trap.Armed)
            {
                state.Features.DoorTraps[doorKey] = trap with { Detected = true };
                detected.Add(target.Label);
            }
        }
        else if (target is { Kind: WorldTargetKind.Object, Key: string objKey })
        {
            if (EffectiveObjectTrap(state.Features, objKey, target.Descriptor) is WorldTrapState trap && trap.Armed)
            {
                WorldObjectState objState = GetOrCreateObjectState(state.Features, objKey);
                objState.Trap = trap with { Detected = true };
                detected.Add(target.Label);
            }
        }
        else
        {
            int radius = operation.TryGetProperty("radius", out _)
                ? Math.Max(0, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.radius", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.radius"), scope).Number)))
                : 2;

            // Scan doors within radius
            AreaMap map = runner.Grid.Map(state.Area);
            if (state.Area.Json.TryGetProperty("doors", out JsonElement doors) && doors.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement descriptor in doors.EnumerateArray())
                {
                    JsonElement at = descriptor.GetProperty("at");
                    int dx = at[0].GetInt32();
                    int dy = at[1].GetInt32();
                    Facings.TryParse(descriptor.GetProperty("facing").GetString()!, out Facing facing);
                    (int ox, int oy) = StepCell(dx, dy, facing);
                    (_, _, int dist) = NearestEndpoint(state.X, state.Y, dx, dy, ox, oy, map);
                    if (dist > radius)
                    {
                        continue;
                    }

                    string edgeKey = state.EdgeKey(state.Area, new AreaEdge(dx, dy, facing));
                    if (runner.Doors.EffectiveDoorTrap(edgeKey, descriptor) is WorldTrapState trap && trap.Armed)
                    {
                        state.Features.DoorTraps[edgeKey] = trap with { Detected = true };
                        detected.Add(descriptor.GetProperty("id").GetString()!);
                    }
                }
            }

            // Scan runtime door traps without descriptors within radius
            foreach ((string edgeKey, WorldTrapState trap) in state.Features.DoorTraps.ToList())
            {
                if (!trap.Armed || !edgeKey.StartsWith($"{state.Area.QualifiedId}|", StringComparison.Ordinal))
                {
                    continue;
                }

                string label = edgeKey[(state.Area.QualifiedId.Length + 1)..];
                state.Features.DoorTraps[edgeKey] = trap with { Detected = true };
                if (!detected.Contains(label, StringComparer.Ordinal))
                {
                    detected.Add($"door at {label}");
                }
            }

            // Scan area.objects within radius
            foreach (AreaObjects.AreaObjectEntry entry in runner.AreaObjects.ActiveObjectsInArea(state.Area, reachableOnly: false))
            {
                if (Chebyshev(state.X, state.Y, entry.X, entry.Y) > radius)
                {
                    continue;
                }

                string entryKey = $"{state.Area.QualifiedId}@{entry.Id}";
                if (EffectiveObjectTrap(state.Features, entryKey, entry.Json) is WorldTrapState trap && trap.Armed)
                {
                    WorldObjectState objState = GetOrCreateObjectState(state.Features, entryKey);
                    objState.Trap = trap with { Detected = true };
                    detected.Add(entry.Name);
                }
            }
        }

        facts.Add(new TextFact(detected.Count > 0
            ? $"Traps detected on: {string.Join(", ", detected)}."
            : "No armed traps are detected."));
    }

    private static void ApplySetTrap(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        WorldSpellTarget? target,
        Evaluator evaluator,
        Scope scope,
        List<PlayFact> facts)
    {
        if (target is null || target.Key is null || target.Kind is not (WorldTargetKind.Door or WorldTargetKind.Object))
        {
            facts.Add(new RefusedFact("there is no door or object targeted to trap."));
            return;
        }

        string damage = "1d6";
        if (operation.TryGetProperty("damage", out JsonElement dmgEl))
        {
            damage = dmgEl.ValueKind == JsonValueKind.String
                ? dmgEl.GetString()!
                : CampaignRunner.Located(owner, $"{path}.damage", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.damage"), scope).Number).ToString(CultureInfo.InvariantCulture);
        }

        string? track = operation.TryGetProperty("track", out _)
            ? runner.Rules.Reference(owner, $"{path}.track").QualifiedId
            : null;
        string? text = operation.TryGetProperty("text", out JsonElement textEl) && textEl.ValueKind == JsonValueKind.String
            ? textEl.GetString()
            : null;
        int? dc = operation.TryGetProperty("disarm_dc", out JsonElement dcEl) && dcEl.ValueKind == JsonValueKind.Number
            ? dcEl.GetInt32()
            : null;

        WorldTrapState trap = new(Armed: true, Detected: true, damage, track, text, dc);
        if (target.Kind == WorldTargetKind.Door)
        {
            runner.State.Features.DoorTraps[target.Key] = trap;
        }
        else
        {
            WorldObjectState objState = GetOrCreateObjectState(runner.State.Features, target.Key);
            objState.Trap = trap;
        }

        facts.Add(new TextFact($"A trap is armed on {target.Label}."));
    }

    private static void ApplyDisarmTrap(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        WorldSpellTarget? target,
        Character? selfCharacter,
        int? selfMember,
        Creature selfCreature,
        Evaluator evaluator,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (target is null || target.Key is null || target.Kind is not (WorldTargetKind.Door or WorldTargetKind.Object))
        {
            facts.Add(new RefusedFact("there is no door or object targeted to disarm."));
            return;
        }

        WorldTrapState? trap = target.Kind == WorldTargetKind.Door
            ? runner.Doors.EffectiveDoorTrap(target.Key, target.Descriptor)
            : EffectiveObjectTrap(runner.State.Features, target.Key, target.Descriptor);
        if (trap is null || !trap.Armed)
        {
            facts.Add(new TextFact($"There is no armed trap on {target.Label}."));
            return;
        }

        if (operation.TryGetProperty("check", out _))
        {
            Definition check = runner.Rules.Reference(owner, $"{path}.check");
            CheckResult result = evaluator.Check(check, selfCreature, null);
            if (!result.Success)
            {
                facts.Add(new TextFact($"Failed to disarm the trap on {target.Label}."));
                return;
            }
        }

        WorldTrapState disarmed = trap with { Armed = false, Detected = true };
        if (target.Kind == WorldTargetKind.Door)
        {
            runner.State.Features.DoorTraps[target.Key] = disarmed;
        }
        else
        {
            WorldObjectState objState = GetOrCreateObjectState(runner.State.Features, target.Key);
            objState.Trap = disarmed;
        }

        facts.Add(new TextFact($"The trap on {target.Label} is safely disarmed."));
    }

    private static void ApplySetObjectState(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        WorldSpellTarget? target,
        Evaluator evaluator,
        Scope scope,
        List<PlayFact> facts)
    {
        string? targetKey = null;
        string? targetLabel = null;
        if (operation.TryGetProperty("object", out JsonElement explicitObjEl) && explicitObjEl.ValueKind == JsonValueKind.String)
        {
            string objectId = explicitObjEl.GetString()!;
            if (runner.AreaObjects.FindObjectById(runner.State.Area, objectId) is (JsonElement foundObj, _, string foundKey))
            {
                targetKey = foundKey;
                targetLabel = foundObj.GetProperty("name").GetString()!;
            }
        }
        else if (target is not null && target.Key is not null && target.Kind == WorldTargetKind.Object)
        {
            targetKey = target.Key;
            targetLabel = target.Label;
        }

        if (targetKey is null || targetLabel is null)
        {
            facts.Add(new RefusedFact("there is no map object targeted."));
            return;
        }

        string key = operation.GetProperty("state").GetString()!;
        Value value = CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.value"), scope));
        WorldObjectState objState = GetOrCreateObjectState(runner.State.Features, targetKey);

        string strVal = value.Type switch
        {
            ExprType.Boolean => value.Boolean ? "true" : "false",
            ExprType.Number => value.Number.ToString(CultureInfo.InvariantCulture),
            _ => value.Text,
        };
        objState.Values[key] = strVal;

        if (key.Equals("owner", StringComparison.OrdinalIgnoreCase))
        {
            objState.Owner = strVal;
            facts.Add(new TextFact($"{targetLabel} now belongs to {strVal}."));
        }
        else if (key.Equals("lit", StringComparison.OrdinalIgnoreCase) || key.Equals("burning", StringComparison.OrdinalIgnoreCase))
        {
            bool lit = value.Type == ExprType.Boolean
                ? value.Boolean
                : value.Type == ExprType.Number ? value.Number != 0 : string.Equals(value.Text, "true", StringComparison.OrdinalIgnoreCase);
            objState.Lit = lit;
            facts.Add(new TextFact(lit ? $"{targetLabel} bursts into flame." : $"{targetLabel} is extinguished."));
        }
        else if (key.Equals("locked", StringComparison.OrdinalIgnoreCase) && value.Type == ExprType.Boolean)
        {
            objState.Locked = value.Boolean;
            facts.Add(new TextFact(value.Boolean ? $"{targetLabel} locks tightly." : $"{targetLabel} unlocks."));
        }
        else
        {
            facts.Add(new TextFact($"{targetLabel}'s {key} becomes {strVal}."));
        }
    }

    private static void ApplyMoveObject(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        WorldSpellTarget? target,
        Evaluator evaluator,
        Scope scope,
        List<PlayFact> facts)
    {
        if (target is null || target.Key is null || target.Kind != WorldTargetKind.Object)
        {
            facts.Add(new RefusedFact("there is no map object targeted to move."));
            return;
        }

        if (target.Descriptor.ValueKind == JsonValueKind.Object
            && target.Descriptor.TryGetProperty("movable", out JsonElement movEl)
            && !movEl.GetBoolean())
        {
            facts.Add(new RefusedFact($"{target.Label} cannot be moved."));
            return;
        }

        string dirMode = operation.TryGetProperty("direction", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.String
            ? dirEl.GetString()!
            : "toward";
        int steps = operation.TryGetProperty("steps", out _)
            ? Math.Max(1, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.steps", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.steps"), scope).Number)))
            : 1;

        CampaignState state = runner.State;
        AreaMap map = runner.Grid.PlayerMap(state.Area);
        int cx = target.X;
        int cy = target.Y;
        int moved = 0;

        for (int s = 0; s < steps; s++)
        {
            Facing? stepDir = ResolveMoveDirection(dirMode, cx, cy, state.X, state.Y);
            if (stepDir is not Facing facing)
            {
                break;
            }

            if (runner.Grid.EdgeFor(map, cx, cy, facing) != Edge.Open)
            {
                break;
            }

            (int nx, int ny) = StepCell(cx, cy, facing);
            if (!map.Contains(new GridCell(nx, ny)))
            {
                break;
            }

            cx = nx;
            cy = ny;
            moved++;
        }

        if (moved == 0)
        {
            facts.Add(new RefusedFact($"{target.Label} cannot move any further in that direction."));
            return;
        }

        WorldObjectState objState = GetOrCreateObjectState(state.Features, target.Key);
        objState.X = cx;
        objState.Y = cy;
        facts.Add(new TextFact($"{target.Label} shifts to ({cx}, {cy})."));
    }

    private static Facing? ResolveMoveDirection(string dirMode, int fromX, int fromY, int partyX, int partyY)
    {
        if (Facings.TryParse(dirMode, out Facing explicitDir))
        {
            return explicitDir;
        }

        int dx = partyX - fromX;
        int dy = partyY - fromY;
        if (dx == 0 && dy == 0)
        {
            return null;
        }

        if (dirMode == "away")
        {
            dx = -dx;
            dy = -dy;
        }

        if (Math.Abs(dx) >= Math.Abs(dy))
        {
            return dx > 0 ? Facing.East : Facing.West;
        }

        return dy > 0 ? Facing.South : Facing.North;
    }

    private static void ApplySetObjectVisibility(CampaignRunner runner, JsonElement operation, WorldSpellTarget? target, List<PlayFact> facts)
    {
        if (target is null || target.Key is null || target.Kind != WorldTargetKind.Object)
        {
            facts.Add(new RefusedFact("there is no map object targeted."));
            return;
        }

        string action = operation.GetProperty("action").GetString()!;
        WorldObjectState objState = GetOrCreateObjectState(runner.State.Features, target.Key);
        switch (action)
        {
            case "remove":
                if (runner.Board.RemoveByKey(target.Key, facts))
                {
                    // A runtime object of its own is gone outright; no state stays under its key.
                    runner.State.Features.ObjectStates.Remove(target.Key);
                }
                else
                {
                    objState.Removed = true;
                    objState.Hidden = true;
                }

                facts.Add(new TextFact($"{target.Label} vanishes from the world."));
                break;
            case "hide":
                objState.Hidden = true;
                facts.Add(new TextFact($"{target.Label} fades from sight."));
                break;
            case "reveal":
                objState.Removed = false;
                objState.Hidden = false;
                facts.Add(new TextFact($"{target.Label} reappears."));
                break;
        }
    }

    private static void ApplyTransferItem(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        WorldSpellTarget? target,
        Character? selfCharacter,
        int? selfMember,
        Creature selfCreature,
        Evaluator evaluator,
        Scope scope,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        string fromSpec = operation.TryGetProperty("from", out JsonElement fromEl) && fromEl.ValueKind == JsonValueKind.String
            ? fromEl.GetString()!.Trim()
            : "target";
        string toSpec = operation.TryGetProperty("to", out JsonElement toEl) && toEl.ValueKind == JsonValueKind.String
            ? toEl.GetString()!.Trim()
            : "pack";

        if (operation.TryGetProperty("check", out _))
        {
            Definition check = runner.Rules.Reference(owner, $"{path}.check");
            CheckResult result = evaluator.Check(check, selfCreature, null);
            if (!result.Success)
            {
                string failTarget = target?.Label ?? fromSpec;
                facts.Add(new TextFact($"Failed to transfer an item from {failTarget}."));
                return;
            }
        }

        Definition? requestedItem = operation.TryGetProperty("item", out _)
            ? runner.Rules.Reference(owner, $"{path}.item")
            : null;
        int requestedCount = 1;
        if (operation.TryGetProperty("count", out _))
        {
            decimal raw = CampaignRunner.Located(owner, $"{path}.count", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.count"), scope).Number);
            requestedCount = Math.Max(1, (int)decimal.Truncate(raw));
        }

        string policyOverride = operation.TryGetProperty("policy", out JsonElement policyEl) && policyEl.ValueKind == JsonValueKind.String
            ? policyEl.GetString()!
            : "default";
        string? setOwner = operation.TryGetProperty("set_owner", out JsonElement setOwnerEl) && setOwnerEl.ValueKind == JsonValueKind.String
            ? setOwnerEl.GetString()
            : null;
        string? placeKey = operation.TryGetProperty("place", out JsonElement placeEl) && placeEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(placeEl.GetString())
            ? placeEl.GetString()!.Trim()
            : null;

        Definition area = runner.State.Area;

        if (placeKey is not null)
        {
            ApplyTransferByPlace(runner, area, target, placeKey, toSpec, requestedItem, policyOverride, setOwner, dice, facts);
            return;
        }

        // Legacy spell-targeted actor transfer (from: "target" -> to: "pack")
        if (string.Equals(fromSpec, "target", StringComparison.OrdinalIgnoreCase)
            && string.Equals(toSpec, "pack", StringComparison.OrdinalIgnoreCase)
            && (target is null || target.Kind == WorldTargetKind.Actor))
        {
            ApplyLegacyActorTransfer(runner, target, requestedItem, requestedCount, policyOverride, setOwner, facts);
            return;
        }

        string sourceKind;
        string sourceId;
        string sourceLabel;
        string sourceOwner = "none";
        string sourceTheftPolicy = "allow";
        Definition? sourceOnTheft = null;
        List<ItemCopy>? sourceList = null;
        bool sourceIsPack = false;
        bool sourceIsVault = false;

        if (string.Equals(fromSpec, "pack", StringComparison.OrdinalIgnoreCase))
        {
            sourceKind = "pack";
            sourceId = "pack";
            sourceLabel = "pack";
            sourceIsPack = true;
        }
        else if (string.Equals(fromSpec, "vault", StringComparison.OrdinalIgnoreCase))
        {
            sourceKind = "vault";
            sourceId = "vault";
            sourceLabel = "vault";
            sourceIsVault = true;
        }
        else if (fromSpec.StartsWith("object:", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(fromSpec, "target", StringComparison.OrdinalIgnoreCase) && target?.Kind == WorldTargetKind.Object))
        {
            string objId = fromSpec.StartsWith("object:", StringComparison.OrdinalIgnoreCase)
                ? fromSpec[7..]
                : target!.Descriptor.GetProperty("id").GetString()!;
            var srcContainer = runner.AreaObjects.ContainerOf(area, objId);
            if (srcContainer is null)
            {
                facts.Add(new RefusedFact($"container object '{objId}' was not found in '{area.Id}'."));
                return;
            }

            sourceKind = "object";
            sourceId = objId;
            sourceLabel = srcContainer.Value.Label;
            sourceOwner = srcContainer.Value.Owner;
            sourceTheftPolicy = srcContainer.Value.TheftPolicy;
            sourceOnTheft = srcContainer.Value.OnTheft;
            sourceList = srcContainer.Value.Contents;
        }
        else if (fromSpec.StartsWith("actor:", StringComparison.OrdinalIgnoreCase))
        {
            string actorId = fromSpec[6..];
            sourceKind = "actor";
            sourceId = actorId;
            sourceLabel = actorId;
            sourceOwner = runner.AreaObjects.OwnerOfActor(area, actorId);
            if (string.Equals(sourceOwner, "none", StringComparison.OrdinalIgnoreCase))
            {
                sourceOwner = $"actor:{actorId}";
            }

            sourceList = GetOrInitActorContainer(runner, area, actorId, sourceOwner);
            if (sourceList is null)
            {
                facts.Add(new RefusedFact($"actor '{actorId}' was not found in '{area.Id}'."));
                return;
            }
        }
        else
        {
            facts.Add(new RefusedFact($"unknown transfer source '{fromSpec}'."));
            return;
        }

        if (!TryResolveTransferDestination(runner, area, target, toSpec, facts, out TransferDestination dest))
        {
            return;
        }

        bool takingFromOwned = !sourceIsPack && !sourceIsVault
            && AreaObjects.IsOwnedByOther(sourceOwner)
            && !string.Equals(policyOverride, "ignore_owner", StringComparison.OrdinalIgnoreCase);
        string effectivePolicy = policyOverride is "allow" or "refuse" ? policyOverride : sourceTheftPolicy;

        ItemCopy? firstCandidate = sourceIsPack
            ? PeekPackItem(runner, requestedItem)
            : sourceIsVault
                ? PeekVaultItem(runner, requestedItem)
                : sourceList!.FirstOrDefault(c => requestedItem is null || c.Item == requestedItem);
        if (firstCandidate is null)
        {
            facts.Add(new TextFact($"{sourceLabel} has no matching item to transfer."));
            return;
        }

        if (takingFromOwned && string.Equals(effectivePolicy, "refuse", StringComparison.OrdinalIgnoreCase))
        {
            facts.Add(new TheftFact(sourceKind, sourceId, sourceOwner, firstCandidate.Item, Refused: true));
            facts.Add(new RefusedFact($"cannot take {firstCandidate.DisplayName} from {sourceLabel}: owned by {sourceOwner}."));
            if (sourceOnTheft is not null)
            {
                runner.Chain.Run(sourceOnTheft, dice, facts);
            }

            return;
        }

        int moved = 0;
        ItemCopy? lastMoved = null;
        for (int n = 0; n < requestedCount; n++)
        {
            ItemCopy? candidate = sourceIsPack
                ? PeekPackItem(runner, requestedItem)
                : sourceIsVault
                    ? PeekVaultItem(runner, requestedItem)
                    : sourceList!.FirstOrDefault(c => requestedItem is null || c.Item == requestedItem);
            if (candidate is null)
            {
                break;
            }

            ItemCopy outgoing = setOwner is not null
                ? candidate.WithOwner(string.Equals(setOwner, "none", StringComparison.OrdinalIgnoreCase) ? null : setOwner)
                : candidate;

            if (!dest.CanAccept(outgoing, facts))
            {
                break;
            }

            if (sourceIsPack)
            {
                if (!TakePackItem(runner, candidate))
                {
                    break;
                }
            }
            else if (sourceIsVault)
            {
                if (!TakeVaultItem(runner, candidate))
                {
                    break;
                }
            }
            else
            {
                sourceList!.Remove(candidate);
            }

            if (!dest.TryAdd(outgoing, facts))
            {
                // Restore source cleanly if post-removal capacity changed (for example, dynamic weight limit).
                if (sourceIsPack)
                {
                    runner.Packs.Stow(runner.State, candidate);
                }
                else if (sourceIsVault)
                {
                    runner.State.Domains.Find(VaultDomain.Section)?.Stored.Add(candidate);
                }
                else
                {
                    sourceList!.Add(candidate);
                }

                break;
            }

            lastMoved = outgoing;
            moved++;
        }

        if (moved == 0)
        {
            return;
        }

        runner.State.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
        if (dest.FloorArea is Definition destFloorArea)
        {
            runner.Puzzles.SyncWeightedTriggers(destFloorArea, dice, facts);
        }

        if (takingFromOwned)
        {
            facts.Add(new TheftFact(sourceKind, sourceId, sourceOwner, lastMoved?.Item, Refused: false));
        }

        string qty = moved > 1 ? $"{moved}x " : "";
        facts.Add(new TextFact($"Transferred {qty}{lastMoved!.DisplayName} from {sourceLabel} to {dest.Label}."));

        if (takingFromOwned && sourceOnTheft is not null)
        {
            runner.Chain.Run(sourceOnTheft, dice, facts);
        }
    }

    private readonly record struct TransferDestination(
        string Label,
        Func<ItemCopy, List<PlayFact>, bool> CanAccept,
        Func<ItemCopy, List<PlayFact>, bool> TryAdd,
        Definition? FloorArea = null);

    private static bool TryFindPackPlacement(
        CampaignRunner runner,
        Character? specificMember,
        ItemCopy item,
        out Pack targetPack,
        out int freeCell,
        out string refusal)
    {
        targetPack = null!;
        freeCell = -1;
        refusal = "";
        (int w, int h) = PackRules.ItemSize(item.Item);

        if (runner.Packs.Shared)
        {
            int free = runner.State.Inventory.FindFreeRect(w, h, runner.Packs.Columns, runner.Packs.Spaces);
            if (free < 0)
            {
                refusal = $"there is no room in the pack for {item.DisplayName}.";
                return false;
            }

            if (runner.Packs.WeightRefusal(runner, null, item.TotalWeight) is string sharedOverweight)
            {
                refusal = sharedOverweight;
                return false;
            }

            targetPack = runner.State.Inventory;
            freeCell = free;
            return true;
        }

        if (specificMember is not null)
        {
            int free = specificMember.Pack.FindFreeRect(w, h, runner.Packs.Columns, runner.Packs.Spaces);
            if (free < 0)
            {
                refusal = $"there is no room in {specificMember.Name}'s pack for {item.DisplayName}.";
                return false;
            }

            if (runner.Packs.WeightRefusal(runner, specificMember, item.TotalWeight) is string memberOverweight)
            {
                refusal = memberOverweight;
                return false;
            }

            targetPack = specificMember.Pack;
            freeCell = free;
            return true;
        }

        string? weightRefusal = null;
        foreach (Character member in runner.State.Party)
        {
            int free = member.Pack.FindFreeRect(w, h, runner.Packs.Columns, runner.Packs.Spaces);
            if (free < 0)
            {
                continue;
            }

            if (runner.Packs.WeightRefusal(runner, member, item.TotalWeight) is string overweight)
            {
                weightRefusal ??= overweight;
                continue;
            }

            targetPack = member.Pack;
            freeCell = free;
            return true;
        }

        refusal = weightRefusal ?? $"there is no room in the pack for {item.DisplayName}.";
        return false;
    }

    private static bool TryResolveTransferDestination(
        CampaignRunner runner,
        Definition area,
        WorldSpellTarget? target,
        string toSpec,
        List<PlayFact> facts,
        out TransferDestination dest)
    {
        dest = default;
        if (string.Equals(toSpec, "pack", StringComparison.OrdinalIgnoreCase))
        {
            dest = new TransferDestination(
                "pack",
                (item, sink) =>
                {
                    if (!TryFindPackPlacement(runner, null, item, out _, out _, out string refusal))
                    {
                        sink.Add(new RefusedFact(refusal));
                        return false;
                    }

                    return true;
                },
                (item, sink) =>
                {
                    if (!TryFindPackPlacement(runner, null, item, out Pack targetPack, out int freeCell, out string refusal))
                    {
                        sink.Add(new RefusedFact(refusal));
                        return false;
                    }

                    targetPack.Put(freeCell, item);
                    return true;
                });
            return true;
        }

        if (toSpec.StartsWith("pack:", StringComparison.OrdinalIgnoreCase))
        {
            string token = toSpec[5..].Trim();
            if (!CampaignRunner.TryResolveMemberToken(runner.State.Party, token, out int memberOneBased))
            {
                facts.Add(new RefusedFact($"party member '{token}' was not found for transfer destination '{toSpec}'."));
                return false;
            }

            Character member = runner.State.Party[memberOneBased - 1];
            dest = new TransferDestination(
                $"{member.Name}'s pack",
                (item, sink) =>
                {
                    if (!TryFindPackPlacement(runner, member, item, out _, out _, out string refusal))
                    {
                        sink.Add(new RefusedFact(refusal));
                        return false;
                    }

                    return true;
                },
                (item, sink) =>
                {
                    if (!TryFindPackPlacement(runner, member, item, out Pack targetPack, out int freeCell, out string refusal))
                    {
                        sink.Add(new RefusedFact(refusal));
                        return false;
                    }

                    targetPack.Put(freeCell, item);
                    return true;
                });
            return true;
        }

        if (string.Equals(toSpec, "vault", StringComparison.OrdinalIgnoreCase))
        {
            VaultState? vault = runner.State.Domains.Find(VaultDomain.Section);
            if (vault is null)
            {
                facts.Add(new RefusedFact("vault storage is not available in this campaign."));
                return false;
            }

            dest = new TransferDestination(
                "vault",
                (_, _) => true,
                (item, _) => { vault.Stored.Add(item); return true; });
            return true;
        }

        if (toSpec.StartsWith("floor:", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = toSpec[6..].Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length != 2
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fx)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fy))
            {
                facts.Add(new RefusedFact($"floor transfer destination must be 'floor:<x>,<y>', not '{toSpec}'."));
                return false;
            }

            dest = new TransferDestination(
                $"floor ({fx},{fy})",
                (_, _) => true,
                (item, _) =>
                {
                    runner.State.Features.FloorItems.Add(new FloorItem
                    {
                        Area = area,
                        X = fx,
                        Y = fy,
                        Copy = item,
                        Count = 1,
                    });
                    return true;
                },
                FloorArea: area);
            return true;
        }

        if (toSpec.StartsWith("object:", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(toSpec, "target", StringComparison.OrdinalIgnoreCase) && target?.Kind == WorldTargetKind.Object))
        {
            string objId = toSpec.StartsWith("object:", StringComparison.OrdinalIgnoreCase)
                ? toSpec[7..]
                : target!.Descriptor.GetProperty("id").GetString()!;
            var dstContainer = runner.AreaObjects.ContainerOf(area, objId);
            if (dstContainer is null)
            {
                facts.Add(new RefusedFact($"container object '{objId}' was not found in '{area.Id}'."));
                return false;
            }

            List<ItemCopy> destList = dstContainer.Value.Contents;
            int destSpaces = dstContainer.Value.Spaces;
            decimal? destMaxWeight = dstContainer.Value.MaxWeight;
            string destLabel = dstContainer.Value.Label;
            dest = new TransferDestination(
                destLabel,
                (item, sink) =>
                {
                    if (destList.Count >= destSpaces)
                    {
                        sink.Add(new RefusedFact($"{destLabel} is full ({destSpaces} spaces)."));
                        return false;
                    }

                    if (destMaxWeight is decimal limit && destList.Sum(c => c.TotalWeight) + item.TotalWeight > limit)
                    {
                        sink.Add(new RefusedFact($"{destLabel} cannot hold that much weight (limit {limit})."));
                        return false;
                    }

                    return true;
                },
                (item, _) => { destList.Add(item); return true; });
            return true;
        }

        if (toSpec.StartsWith("actor:", StringComparison.OrdinalIgnoreCase))
        {
            string actorId = toSpec[6..];
            string actorOwner = runner.AreaObjects.OwnerOfActor(area, actorId);
            List<ItemCopy>? destList = GetOrInitActorContainer(runner, area, actorId, string.Equals(actorOwner, "none", StringComparison.OrdinalIgnoreCase) ? $"actor:{actorId}" : actorOwner);
            if (destList is null)
            {
                facts.Add(new RefusedFact($"actor '{actorId}' was not found in '{area.Id}'."));
                return false;
            }

            dest = new TransferDestination(
                actorId,
                (_, _) => true,
                (item, _) => { destList.Add(item); return true; });
            return true;
        }

        facts.Add(new RefusedFact($"unknown transfer destination '{toSpec}'."));
        return false;
    }

    private static void ApplyTransferByPlace(
        CampaignRunner runner,
        Definition area,
        WorldSpellTarget? target,
        string placeKey,
        string toSpec,
        Definition? requestedItem,
        string policyOverride,
        string? setOwner,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Conditions.ResolvedItemPlace? resolved = Conditions.ItemPlaceResolver.TryResolve(runner, placeKey);
        if (resolved is null)
        {
            facts.Add(new RefusedFact($"no item copy was found at place '{placeKey}'."));
            return;
        }

        if (requestedItem is not null && resolved.Copy.Item != requestedItem)
        {
            facts.Add(new RefusedFact($"item at place '{placeKey}' is {resolved.Copy.DisplayName}, not {requestedItem.Name}."));
            return;
        }

        if (!TryResolveTransferDestination(runner, area, target, toSpec, facts, out TransferDestination dest))
        {
            return;
        }

        bool takingFromOwned = resolved.SourceKind is "object" or "actor" or "floor"
            && AreaObjects.IsOwnedByOther(resolved.SourceOwner)
            && !string.Equals(policyOverride, "ignore_owner", StringComparison.OrdinalIgnoreCase);
        string effectivePolicy = policyOverride is "allow" or "refuse" ? policyOverride : resolved.TheftPolicy;
        if (takingFromOwned && string.Equals(effectivePolicy, "refuse", StringComparison.OrdinalIgnoreCase))
        {
            facts.Add(new TheftFact(resolved.SourceKind, resolved.SourceId, resolved.SourceOwner, resolved.Copy.Item, Refused: true));
            facts.Add(new RefusedFact($"cannot take {resolved.Copy.DisplayName} from {resolved.HolderLabel}: owned by {resolved.SourceOwner}."));
            if (resolved.OnTheft is not null)
            {
                runner.Chain.Run(resolved.OnTheft, dice, facts);
            }

            return;
        }

        ItemCopy outgoing = setOwner is not null
            ? resolved.Copy.WithOwner(string.Equals(setOwner, "none", StringComparison.OrdinalIgnoreCase) ? null : setOwner)
            : resolved.Copy;
        if (!dest.CanAccept(outgoing, facts))
        {
            return;
        }

        Action? undo = resolved.TakeWithUndo is not null ? resolved.TakeWithUndo() : null;
        if (undo is null)
        {
            resolved.Take();
        }

        if (!dest.TryAdd(outgoing, facts))
        {
            undo?.Invoke();
            return;
        }

        runner.State.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();

        Definition? srcFloorArea = resolved.Place.Kind == Conditions.EntityPlaceKind.FloorItem
            ? (!string.IsNullOrEmpty(resolved.Place.AreaId)
                && runner.Rules.Find(DefinitionTypes.Area, resolved.Place.AreaId, out _) is Definition resolvedArea
                    ? resolvedArea
                    : area)
            : null;
        if (srcFloorArea is not null)
        {
            runner.Puzzles.SyncWeightedTriggers(srcFloorArea, dice, facts);
        }

        if (dest.FloorArea is Definition destFloorArea && destFloorArea != srcFloorArea)
        {
            runner.Puzzles.SyncWeightedTriggers(destFloorArea, dice, facts);
        }

        if (takingFromOwned)
        {
            facts.Add(new TheftFact(resolved.SourceKind, resolved.SourceId, resolved.SourceOwner, outgoing.Item, Refused: false));
        }

        facts.Add(new TextFact($"Transferred {outgoing.DisplayName} from {resolved.HolderLabel} to {dest.Label}."));
        if (takingFromOwned && resolved.OnTheft is not null)
        {
            runner.Chain.Run(resolved.OnTheft, dice, facts);
        }
    }

    private static ItemCopy? PeekVaultItem(CampaignRunner runner, Definition? requestedItem)
    {
        VaultState? vault = runner.State.Domains.Find(VaultDomain.Section);
        return vault?.Stored.Copies.FirstOrDefault(c => requestedItem is null || c.Item == requestedItem);
    }

    private static bool TakeVaultItem(CampaignRunner runner, ItemCopy copy)
    {
        VaultState? vault = runner.State.Domains.Find(VaultDomain.Section);
        if (vault is null)
        {
            return false;
        }

        for (int i = 0; i < vault.Stored.CopyCells.Count; i++)
        {
            if (ReferenceEquals(vault.Stored.CopyCells[i], copy))
            {
                vault.Stored.RemoveAt(i);
                return true;
            }
        }

        return false;
    }

    private static void ApplyLegacyActorTransfer(
        CampaignRunner runner,
        WorldSpellTarget? target,
        Definition? requestedItem,
        int requestedCount,
        string policyOverride,
        string? setOwner,
        List<PlayFact> facts)
    {
        if (target is null || target.Key is null || target.Kind != WorldTargetKind.Actor)
        {
            facts.Add(new RefusedFact("there is no creature targeted to transfer an item from."));
            return;
        }

        if (target.Descriptor.ValueKind != JsonValueKind.Object)
        {
            facts.Add(new TextFact($"{target.Label} carries nothing to take."));
            return;
        }

        string actorId = target.Descriptor.GetProperty("id").GetString()!;
        string actorOwner = runner.AreaObjects.OwnerOfActor(runner.State.Area, actorId);
        if (string.Equals(actorOwner, "none", StringComparison.OrdinalIgnoreCase))
        {
            actorOwner = $"actor:{actorId}";
        }

        List<ItemCopy>? actorItems = GetOrInitActorContainer(runner, runner.State.Area, actorId, actorOwner);
        if (actorItems is null || actorItems.Count == 0)
        {
            facts.Add(new TextFact($"{target.Label} has no matching item left to take."));
            return;
        }

        int moved = 0;
        for (int i = 0; i < requestedCount; i++)
        {
            ItemCopy? candidate = actorItems.FirstOrDefault(c => requestedItem is null || c.Item == requestedItem);
            if (candidate is null)
            {
                break;
            }

            ItemCopy outgoing = candidate;
            if (setOwner is not null)
            {
                outgoing = outgoing.WithOwner(string.Equals(setOwner, "none", StringComparison.OrdinalIgnoreCase) ? null : setOwner);
            }
            else if (AreaObjects.IsOwnedByOther(actorOwner) && string.IsNullOrEmpty(outgoing.Owner))
            {
                outgoing = outgoing.WithOwner(actorOwner);
            }

            if (!TryFindPackPlacement(runner, null, outgoing, out Pack targetPack, out int freeCell, out string refusal))
            {
                facts.Add(new RefusedFact(refusal));
                break;
            }

            actorItems.Remove(candidate);
            targetPack.Put(freeCell, outgoing);
            if (!string.Equals(policyOverride, "ignore_owner", StringComparison.OrdinalIgnoreCase) && AreaObjects.IsOwnedByOther(actorOwner))
            {
                facts.Add(new TheftFact("actor", actorId, actorOwner, outgoing.Item, Refused: false));
            }

            facts.Add(new TextFact($"Transferred {outgoing.DisplayName} from {target.Label}."));
            moved++;
        }

        if (moved == 0 && !facts.Any(f => f is RefusedFact))
        {
            facts.Add(new TextFact($"{target.Label} has no matching item left to take."));
        }
    }

    /// <summary>
    /// Reads an area actor's inventory without mutating <c>runner.State.Features.ObjectStates</c>.
    /// Used by read-only/dry-run target lookups and child enumeration (such as <c>tales interact explain</c>).
    /// </summary>
    internal static List<ItemCopy>? PeekActorContainer(CampaignRunner runner, Definition area, string actorId, string defaultOwner)
    {
        if (!TryFindActorDefinition(area, actorId, out int index, out JsonElement actorEl))
        {
            return null;
        }

        string key = $"actor:{area.QualifiedId}@{actorId}";
        if (runner.State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? existing) && existing.Contents is not null)
        {
            return existing.Contents;
        }

        return BuildInitialActorItems(runner, area, actorId, index, actorEl, defaultOwner);
    }

    internal static List<ItemCopy>? GetOrInitActorContainer(CampaignRunner runner, Definition area, string actorId, string defaultOwner)
    {
        if (!TryFindActorDefinition(area, actorId, out int index, out JsonElement actorEl))
        {
            return null;
        }

        string key = $"actor:{area.QualifiedId}@{actorId}";
        WorldObjectState objState = GetOrCreateObjectState(runner.State.Features, key);
        objState.Contents ??= BuildInitialActorItems(runner, area, actorId, index, actorEl, defaultOwner);
        return objState.Contents;
    }

    private static bool TryFindActorDefinition(Definition area, string actorId, out int index, out JsonElement foundActor)
    {
        index = 0;
        foundActor = default;
        if (!area.Json.TryGetProperty("actors", out JsonElement actors))
        {
            return false;
        }

        foreach (JsonElement actor in actors.EnumerateArray())
        {
            if (string.Equals(actor.GetProperty("id").GetString(), actorId, StringComparison.Ordinal))
            {
                foundActor = actor;
                return true;
            }

            index++;
        }

        return false;
    }

    private static List<ItemCopy> BuildInitialActorItems(
        CampaignRunner runner,
        Definition area,
        string actorId,
        int actorIndex,
        JsonElement actorEl,
        string defaultOwner)
    {
        List<ItemCopy> initial = [];
        if (actorEl.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            string legacyPrefix = $"{area.QualifiedId}@{actorId}";
            int itemIdx = 0;
            foreach (JsonElement _ in itemsEl.EnumerateArray())
            {
                if (!runner.State.Features.ActorTakenItems.Contains($"{legacyPrefix}:{itemIdx.ToString(CultureInfo.InvariantCulture)}"))
                {
                    Definition itemDef = runner.Rules.Reference(area, $"$.actors[{actorIndex}].items[{itemIdx}]");
                    ItemCopy copy = ItemCopy.Default(itemDef);
                    if (AreaObjects.IsOwnedByOther(defaultOwner))
                    {
                        copy = copy.WithOwner(defaultOwner);
                    }

                    initial.Add(copy);
                }

                itemIdx++;
            }
        }

        return initial;
    }

    private static ItemCopy? PeekPackItem(CampaignRunner runner, Definition? requestedItem)
    {
        if (runner.Packs.Shared)
        {
            return runner.State.Inventory.Copies.FirstOrDefault(c => requestedItem is null || c.Item == requestedItem);
        }

        foreach (Character member in runner.State.Party)
        {
            ItemCopy? found = member.Pack.Copies.FirstOrDefault(c => requestedItem is null || c.Item == requestedItem);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static bool TakePackItem(CampaignRunner runner, ItemCopy copy)
    {
        if (runner.Packs.Shared)
        {
            return RemoveCopyFromPack(runner.State.Inventory, copy);
        }

        foreach (Character member in runner.State.Party)
        {
            if (RemoveCopyFromPack(member.Pack, copy))
            {
                return true;
            }
        }

        return false;
    }

    private static bool RemoveCopyFromPack(Pack pack, ItemCopy copy)
    {
        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy existing && ReferenceEquals(existing.Identity, copy.Identity))
            {
                pack.Put(cell, (ItemCopy?)null);
                return true;
            }
        }

        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy existing && existing.Equals(copy))
            {
                pack.Put(cell, (ItemCopy?)null);
                return true;
            }
        }

        return false;
    }

    private static void ApplyCopyItem(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        WorldSpellTarget? target,
        Character? selfCharacter,
        Evaluator evaluator,
        Scope scope,
        List<PlayFact> facts)
    {
        if (target is not { Kind: WorldTargetKind.Item, HeldItem: Items.Held held })
        {
            facts.Add(new RefusedFact("there is no carried item targeted to copy."));
            return;
        }

        int count = operation.TryGetProperty("count", out _)
            ? Math.Max(1, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.count", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.count"), scope).Number)))
            : 1;

        for (int i = 0; i < count; i++)
        {
            ItemCopy clone = new(held.Copy.Item, held.Copy.State);
            runner.Packs.Stow(runner.State, clone);
        }

        facts.Add(new TextFact(count == 1
            ? $"Created a copy of {held.Copy.DisplayName}."
            : $"Created {count} copies of {held.Copy.DisplayName}."));
    }

    private static void ApplyEnchantItem(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        WorldSpellTarget? target,
        Character? selfCharacter,
        Evaluator evaluator,
        Scope scope,
        List<PlayFact> facts)
    {
        ItemCopy? initialCopy = null;
        Action<ItemCopy>? replaceCopy = null;
        bool explicitTarget = SceneOperations.HasExplicitItemTarget(operation);
        if (SceneOperations.TryResolveTargetedItem(runner, owner, operation, path, selfCharacter, scope.Self) is HeldItem explicitHeld
            && explicitHeld.Copy is ItemCopy explicitCopy)
        {
            initialCopy = explicitCopy;
            replaceCopy = explicitHeld.Set;
        }
        else if (!explicitTarget && target is { Kind: WorldTargetKind.Item, HeldItem: Items.Held held })
        {
            initialCopy = held.Copy;
            replaceCopy = held.Replace;
        }

        if (initialCopy is null || replaceCopy is null)
        {
            if (operation.TryGetProperty("place", out JsonElement missedPlaceEl)
                && missedPlaceEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(missedPlaceEl.GetString()))
            {
                facts.Add(new RefusedFact($"no item copy was found at place '{missedPlaceEl.GetString()}'."));
            }
            else
            {
                facts.Add(new RefusedFact("there is no carried item targeted to enchant."));
            }

            return;
        }

        ItemCopy updated = initialCopy;
        bool changed = false;

        if (operation.TryGetProperty("to_item", out _))
        {
            Definition upgraded = runner.Rules.Reference(owner, $"{path}.to_item");
            updated = ItemCopy.Default(upgraded);
            changed = true;
        }

        if (operation.TryGetProperty("charges_delta", out _))
        {
            Scope itemScope = scope with { Item = updated };
            decimal delta = CampaignRunner.Located(owner, $"{path}.charges_delta", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.charges_delta"), itemScope).Number);
            decimal currentCharges = updated.State.TryGetValue(ItemStates.Charges, out Value curVal) && curVal.Type == ExprType.Number
                ? curVal.Number
                : 0m;
            int nextCharges = Math.Max(0, (int)decimal.Truncate(currentCharges + delta));
            updated = updated.WithCharges(nextCharges);
            changed = true;
        }

        if (operation.TryGetProperty("state", out JsonElement stateEl) && stateEl.ValueKind == JsonValueKind.String
            && operation.TryGetProperty("value", out _))
        {
            string key = stateEl.GetString()!;
            Scope itemScope = scope with { Item = updated };
            Value val = CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.value"), itemScope));
            if (updated.Carries(key))
            {
                updated = updated.With(key, val);
                changed = true;
            }
        }

        if (!changed)
        {
            facts.Add(new TextFact($"{initialCopy.DisplayName} is unaffected by the enchantment."));
            return;
        }

        replaceCopy(updated);
        facts.Add(new TextFact($"{initialCopy.DisplayName} is enchanted (now {updated.DisplayName})."));
    }

    private static void ApplyGrantVision(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        Evaluator evaluator,
        Scope scope,
        List<PlayFact> facts)
    {
        string kind = operation.GetProperty("kind").GetString()!;
        bool clear = operation.TryGetProperty("clear", out JsonElement clearEl) && clearEl.GetBoolean();
        FeatureState features = runner.State.Features;

        if (clear)
        {
            if (kind == "remote_view")
            {
                if (features.RemoteView is not null)
                {
                    features.RemoteView = null;
                    facts.Add(new TextFact("The remote view fades and your sight returns to the party."));
                }
            }
            else if (features.VisionEffects.RemoveAll(e => string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                facts.Add(new TextFact($"Your {kind.Replace('_', ' ')} fades."));
            }

            return;
        }

        long? expiresStep = null;
        if (operation.TryGetProperty("duration_steps", out _))
        {
            long steps = (long)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.duration_steps", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.duration_steps"), scope).Number));
            if (steps > 0)
            {
                expiresStep = checked(runner.State.ElapsedSteps + steps);
            }
        }

        long? expiresMs = null;
        if (operation.TryGetProperty("duration_ms", out _))
        {
            long ms = (long)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.duration_ms", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.duration_ms"), scope).Number));
            if (ms > 0)
            {
                expiresMs = checked(runner.State.Clock.ElapsedMs + ms);
            }
        }

        if (kind == "remote_view")
        {
            Definition targetArea = operation.TryGetProperty("area", out _)
                ? runner.Rules.Reference(owner, $"{path}.area")
                : runner.State.Area;
            AreaMap map = runner.Grid.Map(targetArea);
            int startX = operation.TryGetProperty("x", out _)
                ? Math.Clamp((int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.x", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.x"), scope).Number)), 0, Math.Max(0, map.Width - 1))
                : targetArea == runner.State.Area ? runner.State.X : 0;
            int startY = operation.TryGetProperty("y", out _)
                ? Math.Clamp((int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.y", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.y"), scope).Number)), 0, Math.Max(0, map.Height - 1))
                : targetArea == runner.State.Area ? runner.State.Y : 0;
            int? maxRange = operation.TryGetProperty("range", out _)
                ? Math.Max(1, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.range", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.range"), scope).Number)))
                : null;
            int? movesLeft = operation.TryGetProperty("moves", out _)
                ? Math.Max(1, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.moves", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.moves"), scope).Number)))
                : null;

            features.RemoteView = new RemoteViewState(
                targetArea.QualifiedId,
                startX,
                startY,
                runner.State.Facing,
                maxRange,
                expiresStep,
                expiresMs,
                movesLeft);
            facts.Add(new TextFact($"A remote viewpoint opens at {targetArea.Name} ({startX}, {startY}). Use 'eye <dir|x y|dismiss>' to steer or end it."));
            facts.Add(runner.Grid.Look());
            return;
        }

        int? radius = operation.TryGetProperty("radius", out _)
            ? Math.Max(1, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.radius", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.radius"), scope).Number)))
            : null;
        features.VisionEffects.RemoveAll(e => string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase));
        features.VisionEffects.Add(new ActiveVisionEffect(kind, radius, expiresStep, expiresMs));
        string label = kind switch
        {
            "infravision" => "Infravision",
            "xray" => "X-ray vision",
            "reveal_hidden" => "True sight",
            _ => kind,
        };
        facts.Add(new TextFact($"{label} takes effect."));
    }

    private static void ApplyRevealArea(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        Evaluator evaluator,
        Scope scope,
        List<PlayFact> facts)
    {
        CampaignState state = runner.State;
        Definition area = state.Area;
        int originX = state.X;
        int originY = state.Y;
        if (state.Features.RemoteView is RemoteViewState remote
            && runner.Rules.Find(DefinitionTypes.Area, remote.AreaId, out _) is Definition remoteArea)
        {
            area = remoteArea;
            originX = remote.X;
            originY = remote.Y;
        }

        int radius = operation.TryGetProperty("radius", out _)
            ? Math.Max(0, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.radius", () => evaluator.Evaluate(runner.Rules.Expression(owner, $"{path}.radius"), scope).Number)))
            : 0;
        bool revealCells = !operation.TryGetProperty("reveal_cells", out JsonElement rc) || rc.GetBoolean();
        bool revealSecrets = !operation.TryGetProperty("reveal_secrets", out JsonElement rs) || rs.GetBoolean();
        bool revealTraps = operation.TryGetProperty("reveal_traps", out JsonElement rt) && rt.GetBoolean();

        AreaMap map = runner.Grid.Map(area);
        int cellsRevealed = 0;
        int secretsRevealed = 0;
        List<string> revealedNames = [];

        bool InRange(int x, int y) => radius <= 0 || Chebyshev(originX, originY, x, y) <= radius;

        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                if (!InRange(x, y))
                {
                    continue;
                }

                if (revealCells)
                {
                    state.RecordExploredCell(area, x, y);
                    cellsRevealed++;
                }

                if (revealSecrets)
                {
                    foreach (Facing dir in new[] { Facing.North, Facing.East, Facing.South, Facing.West })
                    {
                        Edge edge = map.EdgeOf(x, y, dir);
                        if (edge == Edge.Secret)
                        {
                            string key = state.EdgeKey(area, new AreaEdge(x, y, dir));
                            if (state.FoundSecrets.Add(key))
                            {
                                secretsRevealed++;
                                revealedNames.Add($"secret door at ({x},{y}) {Facings.Name(dir)}");
                            }
                        }
                        else if (edge == Edge.Illusory)
                        {
                            string key = state.EdgeKey(area, new AreaEdge(x, y, dir));
                            if (state.FoundIllusions.Add(key))
                            {
                                secretsRevealed++;
                                revealedNames.Add($"illusory wall at ({x},{y}) {Facings.Name(dir)}");
                            }
                        }
                    }
                }
            }
        }

        if (revealSecrets && area.Json.TryGetProperty("objects", out JsonElement objects) && objects.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement obj in objects.EnumerateArray())
            {
                string id = obj.GetProperty("id").GetString()!;
                string key = $"{area.QualifiedId}@{id}";
                (int ox, int oy) = runner.AreaObjects.EffectiveObjectCell(area, id, obj);
                if (InRange(ox, oy) && runner.AreaObjects.IsObjectConcealed(area, id, obj))
                {
                    bool removed = state.Features.ObjectStates.TryGetValue(key, out WorldObjectState? existing) && existing.Removed;
                    if (!removed)
                    {
                        WorldObjectState objState = GetOrCreateObjectState(state.Features, key);
                        objState.Hidden = false;
                        secretsRevealed++;
                        revealedNames.Add(obj.GetProperty("name").GetString()!);
                    }
                }

                idx++;
            }
        }

        if (revealTraps)
        {
            ApplyDetectTrap(runner, owner, operation, path, null, evaluator, scope, facts);
        }

        if (revealedNames.Count > 0)
        {
            facts.Add(new TextFact($"Revealed {cellsRevealed} cell{(cellsRevealed == 1 ? "" : "s")} and hidden features: {string.Join(", ", revealedNames)}."));
        }
        else
        {
            facts.Add(new TextFact($"Revealed {cellsRevealed} cell{(cellsRevealed == 1 ? "" : "s")} in {area.Name}."));
        }
    }

    internal static WorldTrapState? EffectiveObjectTrap(FeatureState features, string objectKey, JsonElement descriptor)
    {
        if (features.ObjectStates.TryGetValue(objectKey, out WorldObjectState? state) && state.Trap is not null)
        {
            return state.Trap.Armed ? state.Trap : null;
        }

        if (descriptor.ValueKind == JsonValueKind.Object
            && descriptor.TryGetProperty("trap", out JsonElement trapEl)
            && trapEl.ValueKind == JsonValueKind.Object)
        {
            string? damage = trapEl.TryGetProperty("damage", out JsonElement dmg) && dmg.ValueKind == JsonValueKind.String ? dmg.GetString() : "1d6";
            string? track = trapEl.TryGetProperty("track", out JsonElement tr) && tr.ValueKind == JsonValueKind.String ? tr.GetString() : null;
            string? text = trapEl.TryGetProperty("text", out JsonElement tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString() : null;
            int? dc = trapEl.TryGetProperty("disarm_dc", out JsonElement dcEl) && dcEl.ValueKind == JsonValueKind.Number ? dcEl.GetInt32() : null;
            return new WorldTrapState(Armed: true, Detected: false, damage, track, text, dc);
        }

        return null;
    }

    internal static void SpringTrapOnParty(CampaignRunner runner, WorldTrapState trap, string sourceLabel, DiceRoller dice, List<PlayFact> facts)
    {
        string narration = string.IsNullOrWhiteSpace(trap.Text) ? $"A trap on {sourceLabel} springs!" : trap.Text;
        facts.Add(new TextFact(narration));

        Character? lead = runner.State.Party.FirstOrDefault();
        if (lead is null)
        {
            return;
        }

        Definition? trackDef = !string.IsNullOrWhiteSpace(trap.Track)
            ? runner.Rules.Find(DefinitionTypes.Track, trap.Track, out _)
            : runner.Rules.Tracks.Values.FirstOrDefault();
        if (trackDef is null)
        {
            return;
        }

        decimal amount = EvaluateTrapDamage(trap.Damage, dice);
        if (amount > 0)
        {
            Creature c = lead.ToCreature();
            Evaluator eval = new(runner.Rules, dice);
            decimal current = eval.TrackCurrent(c, trackDef);
            decimal lowered = Math.Max(eval.TrackMin(c, trackDef) ?? 0m, current - amount);
            if (!lead.Tracks.TryGetValue(trackDef.Id, out TrackValue? tv))
            {
                tv = new TrackValue();
                lead.Tracks[trackDef.Id] = tv;
            }

            tv.Current = lowered;
            facts.Add(new TextFact($"{lead.Name} takes {amount.ToString(CultureInfo.InvariantCulture)} damage from the trap."));
        }
    }

    private static decimal EvaluateTrapDamage(string? spec, DiceRoller dice)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return 1m;
        }

        string trimmed = spec.Trim();
        if (decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal flat))
        {
            return Math.Max(0m, flat);
        }

        int dIdx = trimmed.IndexOf('d', StringComparison.OrdinalIgnoreCase);
        if (dIdx > 0 && dIdx < trimmed.Length - 1
            && int.TryParse(trimmed[..dIdx], out int count) && count > 0
            && int.TryParse(trimmed[(dIdx + 1)..], out int faces) && faces > 0)
        {
            return dice.Roll(count, faces);
        }

        return 1m;
    }

    private static WorldObjectState GetOrCreateObjectState(FeatureState features, string key)
    {
        if (!features.ObjectStates.TryGetValue(key, out WorldObjectState? state))
        {
            state = new WorldObjectState();
            features.ObjectStates[key] = state;
        }

        return state;
    }

    private static int Chebyshev(int x1, int y1, int x2, int y2) => Math.Max(Math.Abs(x1 - x2), Math.Abs(y1 - y2));

    private static bool HasGridLos(AreaMap map, int fromX, int fromY, int toX, int toY)
    {
        if (fromX == toX && fromY == toY)
        {
            return true;
        }

        return GridSearch.CanSee(map, new GridCell(fromX, fromY), new GridCell(toX, toY));
    }

    private static (int X, int Y) StepCell(int x, int y, Facing facing) => facing switch
    {
        Facing.North => (x, y - 1),
        Facing.East => (x + 1, y),
        Facing.South => (x, y + 1),
        _ => (x - 1, y),
    };

    private static (int X, int Y, int Dist) NearestEndpoint(int px, int py, int x1, int y1, int x2, int y2, AreaMap map)
    {
        int d1 = Chebyshev(px, py, x1, y1);
        if (!map.Contains(new GridCell(x2, y2)))
        {
            return (x1, y1, d1);
        }

        int d2 = Chebyshev(px, py, x2, y2);
        return d2 < d1 ? (x2, y2, d2) : (x1, y1, d1);
    }
}
