using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Systemic;

/// <summary>Core-owned closed-vocabulary operation descriptor executed through <see cref="StimulusEngine"/>.</summary>
public sealed record SystemicClosedOp(
    string Op,
    string To = "target",
    string? Stimulus = null,
    decimal Amount = 1m,
    string? Condition = null,
    string? Item = null,
    int Count = 1,
    string? Key = null,
    string? Value = null,
    string? Text = null);

public sealed record SystemicVocabEntry(string Id, string Name, string? Description = null);

public sealed record SystemicMaterialSummary(string Id, string Tag, IReadOnlyList<string> Reactions);

public sealed record SystemicEntitySnapshot(
    string Id,
    string Name,
    string Kind,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Conditions,
    string? Material = null,
    IReadOnlyDictionary<string, string>? State = null,
    bool? Sealed = null,
    IReadOnlyList<string>? Contents = null,
    string? Description = null);

public sealed record SystemicFlowsSnapshot(
    int BurningVoxels,
    double BurningKw,
    double SmokeGrams,
    double WaterCubicMetres,
    string? LocalNote = null);

/// <summary>Full Core snapshot assembled for Tier 2 systemic adjudication (supports 2D board objects and 3D continuous interactables).</summary>
public sealed record SystemicAdjudicationSnapshot(
    string ModuleId,
    string Verb,
    ResolvedEntity? SubjectEntity,
    ResolvedEntity TargetEntity,
    SystemicEntitySnapshot? Subject,
    SystemicEntitySnapshot Target,
    IReadOnlyList<SystemicEntitySnapshot> NearbyEntities,
    IReadOnlyList<SystemicVocabEntry> Stimuli,
    IReadOnlyList<SystemicVocabEntry> Conditions,
    IReadOnlyList<SystemicMaterialSummary> Materials,
    IReadOnlyList<string> ItemIds,
    IReadOnlyList<string> WorldExceptionTags,
    SystemicFlowsSnapshot? Flows);

/// <summary>
/// Core-side bridge for Tier 2 closed-vocabulary systemic adjudication (#13094, #13095):
/// captures 2D/3D entity state, module vocabulary, world exceptions, and local <see cref="FlowsDomain"/>
/// context, and executes validated closed-vocabulary operations through the unified
/// <see cref="StimulusEngine"/> pipeline (emitting standard <c>stimulus.delivered</c> and condition facts).
/// </summary>
public static class OsirisSystemicBridge
{
    public static SystemicAdjudicationSnapshot? CaptureContext(
        CampaignRunner runner,
        string verb,
        string? subjectToken,
        string? targetToken)
    {
        if (string.IsNullOrWhiteSpace(verb) || string.IsNullOrWhiteSpace(targetToken))
        {
            return null;
        }

        SystemicRuntimeState runtime = SystemicDomain.StateOf(runner.State.Domains);
        StimulusEngine.InitializeAreaConditions(runner, runner.State.Area, runtime.ClockIndex);

        ResolvedEntity? target = ResolveEntityFlexible(runner, targetToken, preferInventory: false);
        if (target is null)
        {
            return null;
        }

        ResolvedEntity? subject = string.IsNullOrWhiteSpace(subjectToken)
            ? null
            : ResolveEntityFlexible(runner, subjectToken, preferInventory: true);

        RuleSet rules = runner.Rules;
        List<SystemicVocabEntry> stimuli = rules.OfType(SystemicDefinitions.Stimulus)
            .Select(d => new SystemicVocabEntry(d.Id, d.Name, ReadDescription(d.Json)))
            .ToList();
        List<SystemicVocabEntry> conditions = rules.OfType(DefinitionTypes.Condition)
            .Select(d => new SystemicVocabEntry(d.Id, d.Name, ReadDescription(d.Json)))
            .ToList();
        List<SystemicMaterialSummary> materials = rules.OfType(SystemicDefinitions.Material)
            .Select(d =>
            {
                string tag = d.Json.TryGetProperty("tag", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString()!
                    : d.Id;
                List<string> reactions = SystemicDefinitions.CatchesOf(d)
                    .Select(c => $"{StripPrefix(c.StimulusRef)}>={c.AtLeast}->{StripPrefix(c.BecomesRef ?? c.TransformTo ?? "effect")}")
                    .ToList();
                return new SystemicMaterialSummary(d.Id, tag, reactions);
            })
            .ToList();
        List<string> itemIds = rules.OfType(DefinitionTypes.Item)
            .Select(d => d.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<string> worldExceptions = CollectWorldExceptions(runner, subject, target);
        List<SystemicEntitySnapshot> nearby = CollectNearby(runner, target);
        SystemicFlowsSnapshot? flows = CaptureFlows(runner, target);

        return new SystemicAdjudicationSnapshot(
            runner.State.Campaign.Module,
            verb.Trim().ToLowerInvariant(),
            subject,
            target,
            subject is null ? null : ToSnapshot(subject),
            ToSnapshot(target),
            nearby,
            stimuli,
            conditions,
            materials,
            itemIds,
            worldExceptions,
            flows);
    }

    public static List<PlayFact> ApplyClosedOps(
        CampaignRunner runner,
        SystemicAdjudicationSnapshot snapshot,
        IReadOnlyList<SystemicClosedOp> ops,
        bool consumeSubject,
        string? narrationText,
        ITalesRandom random,
        string sourceTag = "osiris")
    {
        List<PlayFact> facts = [];
        SystemicRuntimeState runtime = SystemicDomain.StateOf(runner.State.Domains);
        StimulusEngine.InitializeAreaConditions(runner, runner.State.Area, runtime.ClockIndex);
        long nowMs = StimulusEngine.CurrentGameMs(runner);
        using ITalesRandomStream stream = random.CreateScoped(runner.State.Seed, $"osiris.{runner.State.Commands}");
        DiceRoller dice = new(random, stream);

        ResolvedEntity? subject = snapshot.SubjectEntity;
        ResolvedEntity target = snapshot.TargetEntity;
        string defaultModule = runner.State.Campaign.Module;

        foreach (SystemicClosedOp op in ops)
        {
            List<EntityPlace> recipients = ResolveRecipients(runner, subject, target, op.To);
            switch (op.Op)
            {
                case "deliver_stimulus":
                {
                    if (string.IsNullOrWhiteSpace(op.Stimulus)
                        || FindDef(runner.Rules, SystemicDefinitions.Stimulus, op.Stimulus, defaultModule) is not Definition stim)
                    {
                        break;
                    }

                    decimal amount = op.Amount > 0m ? op.Amount : 1m;
                    HashSet<string> visited = new(StringComparer.Ordinal);
                    foreach (EntityPlace rec in recipients)
                    {
                        StimulusEngine.DeliverStimulusCore(
                            runner,
                            stim,
                            amount,
                            rec,
                            subject?.Place,
                            nowMs,
                            dice,
                            runtime.ClockIndex,
                            facts,
                            applyCreatureTrackDamage: true,
                            visited,
                            expandedContentsHolders: null);
                    }

                    break;
                }

                case "apply_condition":
                {
                    if (string.IsNullOrWhiteSpace(op.Condition)
                        || FindDef(runner.Rules, DefinitionTypes.Condition, op.Condition, defaultModule) is not Definition cond)
                    {
                        break;
                    }

                    foreach (EntityPlace rec in recipients)
                    {
                        StimulusEngine.ApplyCondition(runner, rec, cond, nowMs, null, null, runtime.ClockIndex, facts, sourceTag);
                    }

                    break;
                }

                case "remove_condition":
                {
                    if (string.IsNullOrWhiteSpace(op.Condition)
                        || FindDef(runner.Rules, DefinitionTypes.Condition, op.Condition, defaultModule) is not Definition cond)
                    {
                        break;
                    }

                    foreach (EntityPlace rec in recipients)
                    {
                        StimulusEngine.RemoveCondition(runner, rec, cond, runtime.ClockIndex, facts, sourceTag);
                    }

                    break;
                }

                case "set_state" or "set_item_state":
                {
                    if (string.IsNullOrWhiteSpace(op.Key))
                    {
                        break;
                    }

                    string key = op.Key.Trim();
                    string val = op.Value ?? "true";
                    foreach (EntityPlace rec in recipients)
                    {
                        if (StimulusEngine.Resolve(runner, rec) is not ResolvedEntity holder)
                        {
                            continue;
                        }

                        if (holder.ItemCopy is not null && holder.UpdateItemCopy is not null)
                        {
                            holder.UpdateItemCopy(copy => ApplyItemStateString(copy, key, val));
                        }
                        else if (op.Op == "set_state" && holder.ObjectState is WorldObjectState os)
                        {
                            os.Values[key] = val;
                            if (string.Equals(key, "locked", StringComparison.OrdinalIgnoreCase) && bool.TryParse(val, out bool lockedBool))
                            {
                                os.Locked = lockedBool;
                            }

                            holder.CommitObjectState?.Invoke();
                        }
                    }

                    break;
                }

                case "transform_item":
                {
                    if (string.IsNullOrWhiteSpace(op.Item))
                    {
                        break;
                    }

                    Definition? nextDef = FindDef(runner.Rules, DefinitionTypes.Item, op.Item, defaultModule);
                    string nextId = nextDef?.QualifiedId ?? op.Item;
                    foreach (EntityPlace rec in recipients)
                    {
                        if (StimulusEngine.Resolve(runner, rec) is ResolvedEntity holder && holder.TransformInto?.Invoke(nextId) == true)
                        {
                            runtime.ClockIndex.Remove(rec);
                            facts.Add(new ConditionTransitionFact(
                                rec.Key,
                                holder.Name,
                                null,
                                null,
                                nextId,
                                sourceTag,
                                TransformedToName: nextDef?.Name ?? StimulusEngine.ResolveTransformDisplayName(runner.Rules, nextId, defaultModule)));
                        }
                    }

                    break;
                }

                case "remove_object":
                {
                    foreach (EntityPlace rec in recipients)
                    {
                        if (StimulusEngine.Resolve(runner, rec) is not ResolvedEntity holder || holder.ObjectState is not WorldObjectState os)
                        {
                            continue;
                        }

                        os.Removed = true;
                        os.ActiveConditions.Clear();
                        if (rec.Kind == EntityPlaceKind.AreaObject && rec.AreaId is string removedArea && rec.TargetId is string removedId)
                        {
                            runner.Board.RemoveByKey(BoardObjects.KeyOf(removedArea, removedId), facts);
                        }

                        if (os.Lit == true)
                        {
                            os.Lit = false;
                        }

                        holder.CommitObjectState?.Invoke();
                        runtime.ClockIndex.Remove(rec);
                        facts.Add(new ConditionTransitionFact(rec.Key, holder.Name, null, null, null, $"removed:{sourceTag}"));
                    }

                    break;
                }

                case "give_item":
                {
                    if (string.IsNullOrWhiteSpace(op.Item)
                        || FindDef(runner.Rules, DefinitionTypes.Item, op.Item, defaultModule) is not Definition giveDef)
                    {
                        break;
                    }

                    int count = Math.Clamp(op.Count, 1, 10);
                    for (int i = 0; i < count; i++)
                    {
                        runner.Packs.Stow(runner.State, new ItemCopy(giveDef));
                    }

                    facts.Add(new TextFact($"Received {giveDef.Name}{(count > 1 ? $" x{count}" : "")}."));
                    break;
                }

                case "spend_charge":
                {
                    int cost = Math.Max(1, (int)Math.Round(op.Amount));
                    foreach (EntityPlace rec in recipients)
                    {
                        if (StimulusEngine.Resolve(runner, rec) is ResolvedEntity holder
                            && holder.ItemCopy is ItemCopy copy
                            && copy.Charges is int current)
                        {
                            holder.UpdateItemCopy?.Invoke(c => c.WithCharges(Math.Max(0, current - cost)));
                        }
                    }

                    break;
                }

                case "text":
                {
                    if (!string.IsNullOrWhiteSpace(op.Text))
                    {
                        facts.Add(new TextFact(op.Text.Trim()));
                    }

                    break;
                }
            }
        }

        if (consumeSubject && subject is not null)
        {
            ConsumeItemIfCarried(runner, subject);
        }

        if (!string.IsNullOrWhiteSpace(narrationText))
        {
            string trimmedNarration = narrationText.Trim();
            if (!facts.OfType<TextFact>().Any(tf => string.Equals(tf.Text.Trim(), trimmedNarration, StringComparison.OrdinalIgnoreCase)))
            {
                facts.Add(new TextFact(trimmedNarration));
            }
        }

        runner.PartyStatus.EnsureEmptyPartyWipeFallback(runner.State.Area, dice, facts);
        return facts;
    }

    /// <summary>
    /// Dev/debug helper backing <c>tales.apply_ops &lt;json&gt;</c> so external tooling such as
    /// <c>scripts/tales-smart-play.ts --apply-safe</c> can execute closed-vocabulary state-mutating ops live.
    /// </summary>
    public static List<PlayFact> ApplyOpsDebugJson(CampaignRunner runner, string jsonPayload, ITalesRandom random)
    {
        List<PlayFact> facts = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonPayload);
            JsonElement root = doc.RootElement;
            string verb = root.TryGetProperty("verb", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.String
                ? vEl.GetString()!
                : "interact";
            string? subjectToken = root.TryGetProperty("subject", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String
                ? sEl.GetString()
                : null;
            string? targetToken = root.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(targetToken))
            {
                facts.Add(new RefusedFact("tales.apply_ops requires a 'target' token."));
                return facts;
            }

            SystemicAdjudicationSnapshot? snap = CaptureContext(runner, verb, subjectToken, targetToken);
            if (snap is null)
            {
                facts.Add(new RefusedFact($"Could not resolve target '{targetToken}'."));
                return facts;
            }

            if (!root.TryGetProperty("operations", out JsonElement opsEl) || opsEl.ValueKind != JsonValueKind.Array)
            {
                facts.Add(new RefusedFact("tales.apply_ops requires an 'operations' array."));
                return facts;
            }

            List<SystemicClosedOp> ops = [];
            foreach (JsonElement el in opsEl.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string opName = el.TryGetProperty("op", out JsonElement opProp) && opProp.ValueKind == JsonValueKind.String
                    ? opProp.GetString()!.Trim()
                    : "";
                string to = el.TryGetProperty("to", out JsonElement toProp) && toProp.ValueKind == JsonValueKind.String
                    ? toProp.GetString()!.Trim()
                    : "target";
                string? stimulus = el.TryGetProperty("stimulus", out JsonElement stProp) && stProp.ValueKind == JsonValueKind.String
                    ? stProp.GetString()
                    : null;
                decimal amount = el.TryGetProperty("amount", out JsonElement amtProp) && amtProp.ValueKind == JsonValueKind.Number
                    ? amtProp.GetDecimal()
                    : 1m;
                string? condition = el.TryGetProperty("condition", out JsonElement cProp) && cProp.ValueKind == JsonValueKind.String
                    ? cProp.GetString()
                    : null;
                string? item = el.TryGetProperty("item", out JsonElement iProp) && iProp.ValueKind == JsonValueKind.String
                    ? iProp.GetString()
                    : null;
                int count = el.TryGetProperty("count", out JsonElement cntProp) && cntProp.ValueKind == JsonValueKind.Number
                    ? cntProp.GetInt32()
                    : 1;
                string? key = el.TryGetProperty("key", out JsonElement kProp) && kProp.ValueKind == JsonValueKind.String
                    ? kProp.GetString()
                    : null;
                string? value = null;
                if (el.TryGetProperty("value", out JsonElement valProp))
                {
                    value = valProp.ValueKind == JsonValueKind.String ? valProp.GetString() : valProp.GetRawText();
                }

                string? text = el.TryGetProperty("text", out JsonElement txProp) && txProp.ValueKind == JsonValueKind.String
                    ? txProp.GetString()
                    : null;
                ops.Add(new SystemicClosedOp(opName, to, stimulus, amount, condition, item, count, key, value, text));
            }

            bool consumeSubject = root.TryGetProperty("consume_subject", out JsonElement csEl) && csEl.ValueKind == JsonValueKind.True;
            string? narration = root.TryGetProperty("text", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                ? nEl.GetString()
                : null;
            return ApplyClosedOps(runner, snap, ops, consumeSubject, narration, random, "osiris-debug");
        }
        catch (JsonException ex)
        {
            facts.Add(new RefusedFact($"Invalid tales.apply_ops JSON: {ex.Message}"));
            return facts;
        }
    }

    internal static string? ReadMaterial(ResolvedEntity entity)
    {
        if (entity.ObjectState is { Values: var vals } && vals.TryGetValue("material", out string? stateMat) && !string.IsNullOrWhiteSpace(stateMat))
        {
            return stateMat.Trim();
        }

        if (entity.ObjectJson is JsonElement json && json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty("material", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(mEl.GetString()))
        {
            return mEl.GetString()!.Trim();
        }

        if (entity.Definition is Definition def
            && def.Json.TryGetProperty("material", out JsonElement dmEl) && dmEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(dmEl.GetString()))
        {
            return dmEl.GetString()!.Trim();
        }

        return null;
    }

    internal static bool? ReadSealed(ResolvedEntity entity)
    {
        if (entity.ObjectState is { Values: var vals } && vals.TryGetValue("sealed", out string? sv))
        {
            if (bool.TryParse(sv, out bool parsed))
            {
                return parsed;
            }
        }

        if (entity.ItemCopy is ItemCopy copy && copy.State.TryGetValue("sealed", out Value itemSealed))
        {
            if (itemSealed.Type == ExprType.Boolean)
            {
                return itemSealed.Boolean;
            }

            if (itemSealed.Type == ExprType.Text && bool.TryParse(itemSealed.Text, out bool parsedText))
            {
                return parsedText;
            }
        }

        if (entity.ObjectJson is JsonElement json && json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty("sealed", out JsonElement sEl) && sEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return sEl.GetBoolean();
        }

        if (entity.Definition is Definition def
            && def.Json.TryGetProperty("sealed", out JsonElement dsEl) && dsEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return dsEl.GetBoolean();
        }

        if (entity.Tags.Any(t =>
            string.Equals(t, "sealed", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("sealed_", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return null;
    }

    private static ResolvedEntity? ResolveEntityFlexible(CampaignRunner runner, string token, bool preferInventory)
    {
        ResolvedEntity? found = InteractionEngine.ResolveEntityToken(runner, token, preferInventory);
        if (found is not null)
        {
            return found;
        }

        // Also match 3D continuous `interactable:<area>@<id>` by local ID or name.
        string areaId = runner.State.Area.QualifiedId;
        string exactPlace = WorldInteractionTargetProvider.InteractablePlace(areaId, token.Trim());
        if (StimulusEngine.Resolve(runner, exactPlace, allowDice: false) is ResolvedEntity direct)
        {
            return direct;
        }

        CampaignContext ctx = new(runner, null, []);
        foreach (WorldTarget wt in runner.Rules.Domains.EnumerateSpatialTargets(ctx, areaId))
        {
            if (string.Equals(wt.LocalId, token.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(wt.Name, token.Trim(), StringComparison.OrdinalIgnoreCase)
                || wt.Aliases.Any(a => string.Equals(a, token.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                if (StimulusEngine.Resolve(runner, wt.Place, allowDice: false) is ResolvedEntity matched)
                {
                    return matched;
                }
            }
        }

        return null;
    }

    private static SystemicEntitySnapshot ToSnapshot(ResolvedEntity entity)
    {
        Dictionary<string, string>? state = null;
        if (entity.ObjectState is { Values.Count: > 0 } os)
        {
            state = new Dictionary<string, string>(os.Values, StringComparer.Ordinal);
        }
        else if (entity.ItemCopy is { State.Count: > 0 } copy)
        {
            state = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach ((string k, Value v) in copy.State)
            {
                state[k] = v.ToString();
            }
        }

        bool? sealedFlag = ReadSealed(entity);
        List<string>? contents = null;
        if (sealedFlag != true && entity.ObjectState?.Contents is { Count: > 0 } objs)
        {
            contents = objs.Select(c => StripPrefix(c.Item.Id)).ToList();
        }
        else if (sealedFlag != true && entity.ObjectJson is JsonElement json && json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty("contents", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Array)
        {
            contents = [];
            foreach (JsonElement item in cEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    contents.Add(StripPrefix(item.GetString()!));
                }
            }
        }

        string? desc = entity.ObjectJson is JsonElement oj ? ReadDescription(oj) : null;
        desc ??= entity.Definition is Definition d ? ReadDescription(d.Json) : null;

        List<string> condList = [];
        foreach (ActiveCondition c in entity.Conditions.Entries)
        {
            condList.Add(c.Condition.Id);
        }

        condList.Sort(StringComparer.OrdinalIgnoreCase);

        return new SystemicEntitySnapshot(
            entity.LocalId ?? entity.DefinitionId ?? entity.Place.Key,
            entity.Name,
            entity.Kind,
            entity.Tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList(),
            condList,
            ReadMaterial(entity),
            state,
            sealedFlag,
            contents,
            desc);
    }

    private static List<string> CollectWorldExceptions(CampaignRunner runner, ResolvedEntity? subject, ResolvedEntity target)
    {
        HashSet<string> exceptions = new(StringComparer.OrdinalIgnoreCase);

        void CollectFromJson(JsonElement json)
        {
            if (json.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (json.TryGetProperty("world_exceptions", out JsonElement we) && we.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement el in we.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                    {
                        exceptions.Add(el.GetString()!.Trim());
                    }
                }
            }
        }

        CollectFromJson(runner.State.Campaign.Json);
        CollectFromJson(runner.State.Area.Json);
        if (target.ObjectJson is JsonElement tj)
        {
            CollectFromJson(tj);
        }

        if (subject?.Definition is Definition sd)
        {
            CollectFromJson(sd.Json);
        }

        foreach (string tag in target.Tags)
        {
            if (tag.StartsWith("world_exception:", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tag, "volatile_spirit", StringComparison.OrdinalIgnoreCase))
            {
                exceptions.Add(tag);
            }
        }

        return exceptions.OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<SystemicEntitySnapshot> CollectNearby(CampaignRunner runner, ResolvedEntity target)
    {
        List<SystemicEntitySnapshot> nearby = [];
        string areaId = runner.State.Area.QualifiedId;
        CampaignContext ctx = new(runner, null, []);
        foreach (WorldTarget wt in runner.Rules.Domains.EnumerateSpatialTargets(ctx, areaId))
        {
            if (string.Equals(wt.Place, target.Place.Key, StringComparison.Ordinal))
            {
                continue;
            }

            if (target.WorldX is double tx && target.WorldY is double ty && wt.Position is WorldPoint wp)
            {
                double dist = Math.Sqrt(((wp.X - tx) * (wp.X - tx)) + ((wp.Y - ty) * (wp.Y - ty)));
                if (dist > 3.5)
                {
                    continue;
                }
            }
            else if (target.X is int gx && target.Y is int gy && wt.Position is WorldPoint gp)
            {
                if (Math.Abs((int)Math.Round(gp.X) - gx) + Math.Abs((int)Math.Round(gp.Y) - gy) > 2)
                {
                    continue;
                }
            }

            if (StimulusEngine.Resolve(runner, wt.Place, allowDice: false) is ResolvedEntity ent)
            {
                nearby.Add(ToSnapshot(ent));
                if (nearby.Count >= 6)
                {
                    break;
                }
            }
        }

        return nearby;
    }

    private static SystemicFlowsSnapshot? CaptureFlows(CampaignRunner runner, ResolvedEntity target)
    {
        IAreaFlows? flows = FlowsDomain.In(runner, runner.State.Area);
        if (flows is null)
        {
            return null;
        }

        FlowSummary summary = flows.Summary();
        string? note = null;
        if (target.WorldX is double wx && target.WorldY is double wy)
        {
            double wz = target.WorldZ ?? 0.5;
            WorldPoint pt = new(runner.State.Area.QualifiedId, wx, wy, wz);
            FireAt fire = flows.Fire(pt);
            WaterAt water = flows.Water(pt);
            AirAt air = flows.Air(pt);
            note = $"at_target: burning={(fire.Burning ? "yes" : "no")} heat={Math.Round(fire.Heat, 1)}, water_depth={Math.Round(water.Depth, 2)}m, smoke={Math.Round(air.Smoke, 2)}";
        }

        return new SystemicFlowsSnapshot(
            summary.BurningVoxels,
            Math.Round(summary.BurningKilowatts, 2),
            Math.Round(summary.SmokeGrams, 2),
            Math.Round(summary.WaterCubicMetres, 3),
            note);
    }

    private static List<EntityPlace> ResolveRecipients(
        CampaignRunner runner,
        ResolvedEntity? subject,
        ResolvedEntity target,
        string to)
    {
        return to switch
        {
            "subject" => subject is not null ? [subject.Place] : [target.Place],
            "actor" or "self" => runner.State.Party.Count > 0 ? [EntityPlace.Character(runner.State.Party[0].Id)] : [target.Place],
            "cell" when target.X is int cx && target.Y is int cy => [EntityPlace.Tile(runner.State.Area.QualifiedId, cx, cy)],
            "adjacent" => CollectAdjacentPlaces(runner, target),
            _ => [target.Place],
        };
    }

    private static List<EntityPlace> CollectAdjacentPlaces(CampaignRunner runner, ResolvedEntity target)
    {
        List<EntityPlace> places = [target.Place];
        string areaId = runner.State.Area.QualifiedId;
        CampaignContext ctx = new(runner, null, []);
        foreach (WorldTarget wt in runner.Rules.Domains.EnumerateSpatialTargets(ctx, areaId))
        {
            if (string.Equals(wt.Place, target.Place.Key, StringComparison.Ordinal))
            {
                continue;
            }

            bool isNear = false;
            if (target.WorldX is double tx && target.WorldY is double ty && wt.Position is WorldPoint wp)
            {
                isNear = Math.Sqrt(((wp.X - tx) * (wp.X - tx)) + ((wp.Y - ty) * (wp.Y - ty))) <= 2.0;
            }
            else if (target.X is int gx && target.Y is int gy && wt.Position is WorldPoint gp)
            {
                isNear = Math.Abs((int)Math.Round(gp.X) - gx) + Math.Abs((int)Math.Round(gp.Y) - gy) <= 1;
            }

            if (isNear && StimulusEngine.Resolve(runner, wt.Place, allowDice: false) is ResolvedEntity ent)
            {
                places.Add(ent.Place);
            }
        }

        return places;
    }

    private static Definition? FindDef(RuleSet rules, DefinitionType type, string id, string defaultModule)
    {
        if (rules.Find(type, id, out _, defaultModule) is Definition d1)
        {
            return d1;
        }

        if (rules.Find(type, id, out _) is Definition d2)
        {
            return d2;
        }

        string bare = StripPrefix(id);
        return rules.OfType(type).FirstOrDefault(d => string.Equals(d.Id, bare, StringComparison.OrdinalIgnoreCase));
    }

    private static ItemCopy ApplyItemStateString(ItemCopy copy, string key, string value)
    {
        if (!copy.State.TryGetValue(key, out Value existing))
        {
            return copy;
        }

        Value next = existing.Type switch
        {
            ExprType.Boolean when bool.TryParse(value, out bool b) => Value.Of(b),
            ExprType.Number when decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal d) => Value.Of(d),
            ExprType.Text => Value.Of(value),
            _ => existing,
        };
        return copy.With(key, next);
    }

    private static void ConsumeItemIfCarried(CampaignRunner runner, ResolvedEntity subject)
    {
        if (ItemPlaceResolver.TryResolve(runner, subject.Place) is ResolvedItemPlace resolved)
        {
            resolved.Take();
        }
    }

    private static string? ReadDescription(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (json.TryGetProperty("description", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dEl.GetString()))
        {
            return dEl.GetString()!.Trim();
        }

        if (json.TryGetProperty("text", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tEl.GetString()))
        {
            return tEl.GetString()!.Trim();
        }

        return null;
    }

    private static string StripPrefix(string id)
    {
        int colon = id.IndexOf(':');
        return colon >= 0 && colon + 1 < id.Length ? id[(colon + 1)..] : id;
    }
}
