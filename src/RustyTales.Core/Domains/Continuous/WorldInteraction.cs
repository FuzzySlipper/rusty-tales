using System.Globalization;
using System.Numerics;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// 3D world-space reticle targeting, perception-gated secret discovery, and
/// world interaction resolution over surfaces/fixtures, 3D doors, locked/trapped
/// containers/chests, corpses, and 3D NPCs.
/// </summary>
public static class WorldInteraction
{
    internal sealed record Candidate(
        string Id,
        string Name,
        string Kind,
        double X,
        double Y,
        double Z,
        double Radius,
        double Reach,
        bool RequiresSight,
        string Label,
        string? Description,
        string? DoorId,
        string? SwitchId,
        bool Locked,
        bool Trapped,
        bool Opened,
        bool Once,
        int? AuthoredIndex,
        JsonElement Json,
        bool IsCorpse,
        bool IsAutoDoor,
        bool IsTacticalNpc = false,
        IDefinition? TacticalInteractEvent = null,
        AreaEdge? MapDoorEdge = null,
        int? DownedCompanionIndex = null,
        FloorItem? FloorPickup = null,
        ActiveActor? AreaActor = null,
        string? AreaObjectId = null,
        DroppedPickup? DroppedPickup = null,
        WorldTarget? Target = null,
        double? Height = null);

    public sealed record Evaluation(
        WorldTargetSummary? Focused,
        WorldTargetSummary? Context,
        string? ContextReason,
        IReadOnlyList<WorldTargetSummary> Candidates);

    public sealed record InteractableSpriteVisual(
        string Id,
        Definition Asset,
        double X,
        double Y,
        double Z,
        float Height);

    /// <summary>
    /// Returns active authored <c>area.interactables</c> with a declared <c>sprite</c> asset to render
    /// as upright 3D billboards in continuous areas. Automatically hides collected/opened pickups and
    /// once-interactables, undiscovered perception secrets, and non-pickup interactables whose <c>when</c> is false.
    /// </summary>
    public static IReadOnlyList<InteractableSpriteVisual> VisibleInteractableSprites(CampaignRunner runner, Definition area)
    {
        if (!area.Json.TryGetProperty("interactables", out JsonElement listEl) || listEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        WorldInteractionState state = WorldInteractionDomain.StateOf(runner.State.Domains);
        List<InteractableSpriteVisual> result = [];
        int idx = 0;
        foreach (JsonElement item in listEl.EnumerateArray())
        {
            string path = $"$.interactables[{idx}]";
            idx++;
            if (!item.TryGetProperty("sprite", out _))
            {
                continue;
            }

            string id = item.GetProperty("id").GetString()!;
            bool autoCollect = item.TryGetProperty("auto_collect", out JsonElement acEl) && acEl.GetBoolean();
            bool once = item.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean();
            string kind = item.TryGetProperty("kind", out JsonElement kEl) ? kEl.GetString()! : "fixture";
            bool opened = state.IsOpened(area.QualifiedId, id);
            if (opened && (autoCollect || once || kind == "pickup"))
            {
                continue;
            }

            bool isSecret = item.TryGetProperty("perception", out _);
            if (isSecret && !state.IsSecretDiscovered(area.QualifiedId, id))
            {
                continue;
            }

            // For auto_collect pickups, `when` gates collectibility (e.g. `self.hp < 100`), not visibility on the floor.
            if (!autoCollect && item.TryGetProperty("when", out _) && !EvalInteractableWhen(runner, area, $"{path}.when"))
            {
                continue;
            }

            Definition asset = runner.Rules.Reference(area, $"{path}.sprite");
            SpatialVec3 pos = ReadPos(item.GetProperty("pos"));
            double baseHeight = item.TryGetProperty("height", out JsonElement hEl)
                ? hEl.GetDouble()
                : asset.Json.TryGetProperty("height", out JsonElement ahEl)
                    ? ahEl.GetDouble()
                    : 0.75;
            double scale = item.TryGetProperty("scale", out JsonElement scEl) ? scEl.GetDouble() : 1.0;
            float height = (float)Math.Max(0.05, baseHeight * scale);
            result.Add(new InteractableSpriteVisual(id, asset, pos.X, pos.Y, pos.Z, height));
        }

        return result;
    }

    /// <summary>Evaluates all currently discoverable 3D targets around the party's continuous pose.</summary>
    public static Evaluation Evaluate(CampaignRunner runner)
    {
        if (!ContinuousWorldDomain.IsActive(runner.State))
        {
            return new Evaluation(null, null, null, []);
        }

        Definition area = runner.State.Area;
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        ContinuousAreaConfig config = ContinuousAreaConfig.Read(area);
        ContinuousReticleConfig reticle = config.Reticle ?? ContinuousReticleConfig.Default;
        WorldInteractionState state = WorldInteractionDomain.StateOf(runner.State.Domains);

        List<Candidate> all = CollectCandidates(runner, area, config, reticle, state, includeUndiscoveredSecrets: false);
        if (all.Count == 0)
        {
            state.PinnedFocusId = null;
            return new Evaluation(null, null, null, []);
        }

        ISpatialSession? session = runner.SpatialBackend is not null ? runner.Continuous.SyncPlaceCollision(area, out _) : null;
        SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);

        List<(Candidate Raw, WorldTargetSummary Summary, double Score)> evaluated = [];
        foreach (Candidate c in all)
        {
            WorldTargetSummary s = Measure(runner, area, c, eye, pose.Yaw, pose.Pitch, reticle, session, focused: false);
            if (s.Distance <= reticle.ScanRadius || s.InReach)
            {
                double score = s.YawDelta + (0.5 * s.PitchDelta) + (s.Distance * 0.25);
                evaluated.Add((c, s, score));
            }
        }

        // Pick focused target among acquirable candidates.
        string? focusedId = null;
        string? focusedPlace = null;
        if (!string.IsNullOrEmpty(state.PinnedFocusId)
            && evaluated.Any(e => e.Summary.Acquirable && MatchesPin(e.Raw, e.Summary, state.PinnedFocusId)))
        {
            var pinned = evaluated.First(e => e.Summary.Acquirable && MatchesPin(e.Raw, e.Summary, state.PinnedFocusId));
            focusedId = pinned.Raw.Id;
            focusedPlace = pinned.Summary.Place;
        }
        else
        {
            state.PinnedFocusId = null;
            var best = evaluated
                .Where(e => e.Summary.Acquirable)
                .OrderBy(e => e.Score)
                .ThenBy(e => e.Summary.Distance)
                .ThenBy(e => e.Raw.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (best.Raw is not null)
            {
                focusedId = best.Raw.Id;
                focusedPlace = best.Summary.Place;
            }
        }

        static bool IsFocusedEntry(Candidate raw, WorldTargetSummary summary, string? fId, string? fPlace) =>
            !string.IsNullOrEmpty(fPlace)
                ? string.Equals(summary.Place, fPlace, StringComparison.OrdinalIgnoreCase)
                : string.Equals(raw.Id, fId, StringComparison.Ordinal);

        List<WorldTargetSummary> summaries = evaluated
            .OrderByDescending(e => IsFocusedEntry(e.Raw, e.Summary, focusedId, focusedPlace))
            .ThenByDescending(e => e.Summary.Acquirable)
            .ThenBy(e => e.Summary.Distance)
            .ThenBy(e => e.Raw.Id, StringComparer.Ordinal)
            .Select(e => IsFocusedEntry(e.Raw, e.Summary, focusedId, focusedPlace) ? e.Summary with { Focused = true } : e.Summary)
            .ToList();

        WorldTargetSummary? focused = summaries.FirstOrDefault(s => s.Focused);
        WorldTargetSummary? contextTarget = focused;
        string? contextReason = null;
        if (focused is null)
        {
            var contextual = evaluated
                .Where(e => e.Summary.InCone && !IsSpent(e.Raw))
                .OrderBy(e => e.Score)
                .ThenBy(e => e.Summary.Distance)
                .FirstOrDefault();
            if (contextual.Raw is not null)
            {
                contextTarget = contextual.Summary;
                contextReason = !contextual.Summary.InSight
                    ? "out_of_sight"
                    : !contextual.Summary.InReach
                        ? "out_of_reach"
                        : "unavailable";
            }
            else
            {
                contextReason = "no_candidate";
            }
        }

        return new Evaluation(focused, contextTarget, contextReason, summaries);
    }

    /// <summary>Cycles or explicitly selects a reticle focus among currently acquirable candidates.</summary>
    public static bool CycleFocus(CampaignRunner runner, string? arg, List<PlayFact> facts)
    {
        Evaluation eval = Evaluate(runner);
        WorldInteractionState state = WorldInteractionDomain.StateOf(runner.State.Domains);
        List<WorldTargetSummary> acquirable = eval.Candidates.Where(c => c.Acquirable).ToList();
        if (acquirable.Count == 0)
        {
            state.PinnedFocusId = null;
            facts.Add(new RefusedFact(eval.Context is not null
                ? DescribeUnreachable(eval.Context)
                : "nothing usable is in reticle focus."));
            return false;
        }

        if (string.IsNullOrWhiteSpace(arg))
        {
            facts.Add(new WorldTargetsFact(eval.Focused?.Id, eval.Context?.Id, eval.ContextReason, eval.Candidates));
            return true;
        }

        if (arg.Equals("next", StringComparison.OrdinalIgnoreCase) || arg.Equals("prev", StringComparison.OrdinalIgnoreCase))
        {
            int curIdx = acquirable.FindIndex(c => string.Equals(c.Id, eval.Focused?.Id, StringComparison.Ordinal));
            int delta = arg.Equals("prev", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
            int nextIdx = curIdx < 0 ? 0 : (curIdx + delta + acquirable.Count) % acquirable.Count;
            state.PinnedFocusId = acquirable[nextIdx].Id;
        }
        else
        {
            string trimmedArg = arg.Trim();
            CampaignContext resolveCtx = new(runner, null, []);
            WorldTarget? resolvedTarget = runner.Rules.Domains.ResolveTarget(resolveCtx, trimmedArg);
            string normArg = AreaObjects.NormalizeNoun(trimmedArg);
            WorldTargetSummary? match = (resolvedTarget is not null
                    ? acquirable.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Place)
                        && c.Place.Equals(resolvedTarget.Place, StringComparison.OrdinalIgnoreCase))
                    : null)
                ?? acquirable.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Place)
                    && c.Place.Equals(trimmedArg, StringComparison.OrdinalIgnoreCase))
                ?? acquirable.FirstOrDefault(c =>
                    c.Id.Equals(trimmedArg, StringComparison.OrdinalIgnoreCase) || c.Name.Equals(trimmedArg, StringComparison.OrdinalIgnoreCase))
                ?? (normArg.Length > 0
                    ? acquirable.FirstOrDefault(c =>
                        AreaObjects.NormalizeNoun(c.Id).Equals(normArg, StringComparison.OrdinalIgnoreCase)
                        || AreaObjects.NormalizeNoun(c.Name).Equals(normArg, StringComparison.OrdinalIgnoreCase))
                      ?? acquirable.FirstOrDefault(c =>
                        AreaObjects.NormalizeNoun(c.Name).Contains(normArg, StringComparison.OrdinalIgnoreCase))
                    : null);
            if (match is null)
            {
                facts.Add(new RefusedFact($"'{arg}' is not currently acquirable in the reticle."));
                return false;
            }

            state.PinnedFocusId = match.Place ?? match.Id;
        }

        Evaluation updated = Evaluate(runner);
        facts.Add(new WorldTargetsFact(updated.Focused?.Id, updated.Context?.Id, updated.ContextReason, updated.Candidates));
        return true;
    }

    /// <summary>Runs passive perception checks on undiscovered secrets within auto_range after moving/arriving.</summary>
    public static void ScanPassiveSecrets(CampaignRunner runner, DiceRoller dice, List<PlayFact> facts)
    {
        if (!ContinuousWorldDomain.IsActive(runner.State))
        {
            return;
        }

        Definition area = runner.State.Area;
        if (!area.Json.TryGetProperty("interactables", out JsonElement listEl))
        {
            return;
        }

        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        ContinuousAreaConfig config = ContinuousAreaConfig.Read(area);
        WorldInteractionState state = WorldInteractionDomain.StateOf(runner.State.Domains);
        ISpatialSession? session = runner.SpatialBackend is not null ? runner.Continuous.SyncPlaceCollision(area, out _) : null;
        SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);

        int idx = 0;
        foreach (JsonElement item in listEl.EnumerateArray())
        {
            string path = $"$.interactables[{idx}]";
            idx++;
            string id = item.GetProperty("id").GetString()!;
            if (state.IsSecretDiscovered(area.QualifiedId, id)
                || !item.TryGetProperty("perception", out JsonElement percEl))
            {
                continue;
            }

            if (item.TryGetProperty("when", out _) && !EvalInteractableWhen(runner, area, $"{path}.when"))
            {
                continue;
            }

            double autoRange = percEl.TryGetProperty("auto_range", out JsonElement arEl) ? arEl.GetDouble() : 0.0;
            if (autoRange <= 0)
            {
                continue;
            }

            SpatialVec3 pos = ReadPos(item.GetProperty("pos"));
            double radius = item.TryGetProperty("radius", out JsonElement radEl) ? radEl.GetDouble() : 0.5;
            double dist = Math.Max(0, Distance3D(eye, pos) - radius);
            if (dist > autoRange)
            {
                continue;
            }

            bool sight = !item.TryGetProperty("sight", out JsonElement sEl) || sEl.GetBoolean();
            string kind = item.TryGetProperty("kind", out JsonElement kEl) ? kEl.GetString()! : "fixture";
            if (sight && !HasLineOfSight(session, eye, pos, radius, SurfaceMarginFor(kind, hasDoor: item.TryGetProperty("door", out _), hasSwitch: item.TryGetProperty("switch", out _), radius)))
            {
                continue;
            }

            if (TryPassivePerception(runner, percEl, out string? discoverer))
            {
                RevealSecret(runner, area, id, item, $"{path}.perception", "passive perception", discoverer, dice, facts);
            }
        }
    }

    internal static bool EvalInteractableWhen(CampaignRunner runner, Definition area, string path)
    {
        Creature? leader = TacticsDomain.ActiveLeader(runner.State)?.ToCreature();
        Evaluator evaluator = new(runner.Rules, null);
        CompiledExpression expr = runner.Rules.Expression(area, path);
        if (leader is null)
        {
            try
            {
                return evaluator.Evaluate(expr, runner.Operations.Scope(null, null, area)).Boolean;
            }
            catch (ExpressionException)
            {
                return false;
            }
        }

        return CampaignRunner.Located(area, path, () =>
            evaluator.Evaluate(expr, runner.Operations.Scope(leader, null, area)).Boolean);
    }

    /// <summary>
    /// Scans authored <c>auto_collect: true</c> interactables and runtime <see cref="WorldInteractionState.DroppedPickups"/>
    /// in the current continuous area; collects any within <c>collect_radius</c> whose <c>when</c> guard holds.
    /// </summary>
    internal static void ScanAutoPickups(CampaignRunner runner, DiceRoller dice, List<PlayFact> facts)
    {
        if (!ContinuousWorldDomain.IsActive(runner.State))
        {
            return;
        }

        Definition area = runner.State.Area;
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        WorldInteractionState state = WorldInteractionDomain.StateOf(runner.State.Domains);

        if (area.Json.TryGetProperty("interactables", out JsonElement listEl))
        {
            int idx = 0;
            foreach (JsonElement item in listEl.EnumerateArray())
            {
                string path = $"$.interactables[{idx}]";
                idx++;
                if (!item.TryGetProperty("auto_collect", out JsonElement acEl) || !acEl.GetBoolean())
                {
                    continue;
                }

                string id = item.GetProperty("id").GetString()!;
                if (state.IsOpened(area.QualifiedId, id))
                {
                    continue;
                }

                SpatialVec3 pos = ReadPos(item.GetProperty("pos"));
                double radius = item.TryGetProperty("collect_radius", out JsonElement crEl) ? crEl.GetDouble() : 1.2;
                double dx = pos.X - pose.X;
                double dy = pos.Y - pose.Y;
                double dz = pos.Z - pose.Z;
                if ((dx * dx) + (dy * dy) + (dz * dz) > radius * radius)
                {
                    continue;
                }

                if (item.TryGetProperty("when", out _) && !EvalInteractableWhen(runner, area, $"{path}.when"))
                {
                    continue;
                }

                string name = item.GetProperty("name").GetString()!;
                state.Opened.Add(WorldInteractionState.Key(area.QualifiedId, id));

                if (item.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrWhiteSpace(textEl.GetString()))
                {
                    facts.Add(new TextFact(textEl.GetString()!));
                }

                if (item.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                {
                    int itemIdx = 0;
                    foreach (JsonElement _ in itemsEl.EnumerateArray())
                    {
                        Definition itemDef = runner.Rules.Reference(area, $"{path}.items[{itemIdx}]");
                        runner.Packs.Stow(runner.State, Characters.ItemCopy.Default(itemDef));
                        itemIdx++;
                    }
                }

                if (item.TryGetProperty("currency", out _) && item.TryGetProperty("amount", out _))
                {
                    Definition curr = runner.Rules.Reference(area, $"{path}.currency");
                    decimal amount = CampaignRunner.Located(area, $"{path}.amount", () =>
                        new Evaluator(runner.Rules, dice).Evaluate(runner.Rules.Expression(area, $"{path}.amount"), runner.Operations.Scope()).Number);
                    amount = runner.Loot.ScaleCurrency("pickup", curr, amount, dice, facts);
                    if (amount > 0)
                    {
                        CurrencyLedger.CreditSplit(runner.State.Party, curr.Id, amount);
                    }
                }

                if (item.TryGetProperty("loot_table", out _))
                {
                    Definition table = runner.Rules.Reference(area, $"{path}.loot_table");
                    runner.Loot.RollLootTables([table], dice, facts);
                }

                if (item.TryGetProperty("operations", out JsonElement opsEl))
                {
                    if (runner.State.Party.Count == 0)
                    {
                        runner.Operations.ApplyToCreature(area, $"{path}.operations", opsEl, new Creature("campaign"), dice, facts);
                    }
                    else
                    {
                        string memberMode = item.TryGetProperty("member", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString()! : "leader";
                        if (memberMode == "party")
                        {
                            for (int m = 0; m < runner.State.Party.Count; m++)
                            {
                                runner.Operations.Apply(area, $"{path}.operations", opsEl, runner.State.Party[m], m + 1, dice, facts, null);
                            }
                        }
                        else
                        {
                            int mIdx = memberMode == "random"
                                ? (int)(dice.Roll(1, runner.State.Party.Count) - 1)
                                : TacticsDomain.ActiveLeaderIndex(runner.State);
                            runner.Operations.Apply(area, $"{path}.operations", opsEl, runner.State.Party[mIdx], mIdx + 1, dice, facts, null);
                        }
                    }
                }

                if (item.TryGetProperty("set", out JsonElement setEl) && setEl.ValueKind == JsonValueKind.Object)
                {
                    Evaluator eval = new(runner.Rules, dice);
                    foreach (JsonProperty prop in setEl.EnumerateObject())
                    {
                        Definition varDef = runner.Rules.Reference(area, $"{path}.set.{prop.Name}");
                        Kernel.Expressions.Value val = CampaignRunner.Located(area, $"{path}.set.{prop.Name}", () =>
                            eval.Evaluate(runner.Rules.Expression(area, $"{path}.set.{prop.Name}"), runner.Operations.Scope()));
                        if (varDef.Json.TryGetProperty("scope", out JsonElement sc) && sc.GetString() == "area")
                        {
                            runner.State.ValuesFor(area)[varDef.Id] = val;
                        }
                        else
                        {
                            runner.State.Variables[varDef.Id] = val;
                        }
                    }
                }

                facts.Add(new WorldInteractionFact(area.QualifiedId, id, name, "pickup", "collect", $"Collected {name}."));

                if (item.TryGetProperty("event", out _) && runner.Rules.References.TryGetValue((area, $"{path}.event"), out Definition? evt))
                {
                    runner.Chain.Run(evt, dice, facts);
                }
                else if (item.TryGetProperty("scene", out _) && runner.Rules.References.TryGetValue((area, $"{path}.scene"), out Definition? scn))
                {
                    runner.Chain.Run(scn, dice, facts);
                }
            }
        }

        if (state.DroppedPickups.Count > 0)
        {
            for (int i = state.DroppedPickups.Count - 1; i >= 0; i--)
            {
                DroppedPickup pickup = state.DroppedPickups[i];
                if (!string.Equals(pickup.AreaId, area.QualifiedId, StringComparison.Ordinal))
                {
                    continue;
                }

                double dx = pickup.X - pose.X;
                double dy = pickup.Y - pose.Y;
                double dz = pickup.Z - pose.Z;
                if ((dx * dx) + (dy * dy) + (dz * dz) > pickup.CollectRadius * pickup.CollectRadius)
                {
                    continue;
                }

                if (!TryStowIntoPartyPack(runner, pickup.Copy, out _))
                {
                    continue;
                }

                state.DroppedPickups.RemoveAt(i);
                runner.State.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
                facts.Add(new WorldInteractionFact(area.QualifiedId, pickup.Id, pickup.Name, "pickup", "collect", $"Picked up {pickup.Name}."));
            }
        }
    }

    /// <summary>Active <c>search</c> command in a continuous 3D area: scans perception-gated secrets within search range.</summary>
    public static void SearchSecrets(CampaignRunner runner, DiceRoller dice, List<PlayFact> facts)
    {
        if (!ContinuousWorldDomain.IsActive(runner.State))
        {
            facts.Add(new RefusedFact("not in a continuous 3D area."));
            return;
        }

        Definition area = runner.State.Area;
        if (!area.Json.TryGetProperty("interactables", out JsonElement listEl))
        {
            facts.Add(new TextFact("You search the surroundings and find nothing hidden."));
            return;
        }

        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        ContinuousAreaConfig config = ContinuousAreaConfig.Read(area);
        ContinuousReticleConfig reticle = config.Reticle ?? ContinuousReticleConfig.Default;
        WorldInteractionState state = WorldInteractionDomain.StateOf(runner.State.Domains);
        ISpatialSession? session = runner.SpatialBackend is not null ? runner.Continuous.SyncPlaceCollision(area, out _) : null;
        SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);
        double defaultSearchRange = Math.Max(reticle.Reach * 1.5, 6.0);

        int found = 0;
        int checkedCount = 0;
        int idx = 0;
        foreach (JsonElement item in listEl.EnumerateArray())
        {
            string path = $"$.interactables[{idx}]";
            idx++;
            string id = item.GetProperty("id").GetString()!;
            if (state.IsSecretDiscovered(area.QualifiedId, id)
                || !item.TryGetProperty("perception", out JsonElement percEl))
            {
                continue;
            }

            if (item.TryGetProperty("when", out _) && !EvalInteractableWhen(runner, area, $"{path}.when"))
            {
                continue;
            }

            SpatialVec3 pos = ReadPos(item.GetProperty("pos"));
            double radius = item.TryGetProperty("radius", out JsonElement radEl) ? radEl.GetDouble() : 0.5;
            double searchRange = percEl.TryGetProperty("search_range", out JsonElement srEl)
                ? srEl.GetDouble()
                : defaultSearchRange;
            double dist = Math.Max(0, Distance3D(eye, pos) - radius);
            if (dist > searchRange)
            {
                continue;
            }

            bool sight = !item.TryGetProperty("sight", out JsonElement sEl) || sEl.GetBoolean();
            string kind = item.TryGetProperty("kind", out JsonElement kEl) ? kEl.GetString()! : "fixture";
            if (sight && !HasLineOfSight(session, eye, pos, radius, SurfaceMarginFor(kind, hasDoor: item.TryGetProperty("door", out _), hasSwitch: item.TryGetProperty("switch", out _), radius)))
            {
                continue;
            }

            checkedCount++;
            if (TryPassivePerception(runner, percEl, out string? discoverer))
            {
                RevealSecret(runner, area, id, item, $"{path}.perception", "perception", discoverer, dice, facts);
                found++;
                continue;
            }

            if (percEl.TryGetProperty("check", out _) && runner.State.Party.Count > 0)
            {
                Definition check = runner.Rules.Reference(area, $"{path}.perception.check");
                (int memberNum, Character actor, CheckResult result) = RollPartyCheck(runner, check, memberIdx: null, dice, facts);
                if (result.Success)
                {
                    RevealSecret(runner, area, id, item, $"{path}.perception", check.Name, actor.Name, dice, facts);
                    found++;
                }
            }
        }

        if (found == 0)
        {
            facts.Add(new TextFact(checkedCount > 0
                ? "You search carefully, but notice nothing out of place."
                : "You search the surroundings and find nothing hidden."));
        }
    }

    private static bool MatchesPin(Candidate raw, WorldTargetSummary summary, string pin) =>
        (!string.IsNullOrWhiteSpace(summary.Place) && string.Equals(summary.Place, pin, StringComparison.OrdinalIgnoreCase))
        || string.Equals(raw.Id, pin, StringComparison.OrdinalIgnoreCase);

    private static Candidate? MatchCandidate(
        CampaignRunner runner,
        Definition area,
        List<Candidate> all,
        string targetToken,
        SpatialVec3 eye,
        double yaw,
        double pitch,
        ContinuousReticleConfig reticle,
        ISpatialSession? session)
    {
        string trimmed = targetToken.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        // 1. Canonical owner-resolved target lookup (`door:...`, `object:...`, `actor:...`, `interactable:...`, `pickup:...`, `floor:...`, `body:...`, `party:...`).
        CampaignContext resolveCtx = new(runner, null, []);
        if (runner.Rules.Domains.ResolveTarget(resolveCtx, trimmed) is WorldTarget resolved
            && all.FirstOrDefault(c => c.Target is not null && string.Equals(c.Target.Place, resolved.Place, StringComparison.OrdinalIgnoreCase)) is Candidate exactResolved)
        {
            return exactResolved;
        }

        if (all.FirstOrDefault(c => c.Target is not null && string.Equals(c.Target.Place, trimmed, StringComparison.OrdinalIgnoreCase)) is Candidate exactPlace)
        {
            return exactPlace;
        }

        if (all.FirstOrDefault(c => c.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase)) is Candidate exactId)
        {
            return exactId;
        }

        if (all.FirstOrDefault(c => c.Target is not null && c.Target.Aliases.Any(a => a.Equals(trimmed, StringComparison.OrdinalIgnoreCase))) is Candidate exactAlias)
        {
            return exactAlias;
        }

        if (all.FirstOrDefault(c => c.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase)) is Candidate exactName)
        {
            return exactName;
        }

        string stripped = AreaObjects.StripLeadingArticles(trimmed);
        string normQuery = AreaObjects.NormalizeNoun(trimmed);
        string normStripped = AreaObjects.NormalizeNoun(stripped);
        if (normQuery.Length == 0 && normStripped.Length == 0)
        {
            return null;
        }

        Candidate? PickNearest(List<Candidate> matches)
        {
            if (matches.Count == 0)
            {
                return null;
            }

            if (matches.Count == 1)
            {
                return matches[0];
            }

            return matches
                .Select(c => (Candidate: c, Summary: Measure(runner, area, c, eye, yaw, pitch, reticle, session, focused: false)))
                .OrderByDescending(e => e.Summary.InReach && e.Summary.InSight)
                .ThenByDescending(e => e.Summary.InReach)
                .ThenBy(e => e.Summary.Distance)
                .ThenBy(e => e.Candidate.Id, StringComparer.Ordinal)
                .First()
                .Candidate;
        }

        // Exact normalized match (apostrophe- and punctuation-insensitive, with or without leading article).
        List<Candidate> exactNorm = all.Where(c =>
        {
            string nId = AreaObjects.NormalizeNoun(c.Id);
            string nName = AreaObjects.NormalizeNoun(c.Name);
            string nStrippedName = AreaObjects.NormalizeNoun(AreaObjects.StripLeadingArticles(c.Name));
            bool aliasMatch = c.Target is not null && c.Target.Aliases.Any(a =>
            {
                string nAlias = AreaObjects.NormalizeNoun(a);
                return (normQuery.Length > 0 && nAlias.Equals(normQuery, StringComparison.OrdinalIgnoreCase))
                    || (normStripped.Length > 0 && nAlias.Equals(normStripped, StringComparison.OrdinalIgnoreCase));
            });
            return aliasMatch
                || (normQuery.Length > 0 && (nId.Equals(normQuery, StringComparison.OrdinalIgnoreCase)
                    || nName.Equals(normQuery, StringComparison.OrdinalIgnoreCase)))
                || (normStripped.Length > 0 && (nId.Equals(normStripped, StringComparison.OrdinalIgnoreCase)
                    || nName.Equals(normStripped, StringComparison.OrdinalIgnoreCase)
                    || nStrippedName.Equals(normStripped, StringComparison.OrdinalIgnoreCase)));
        }).ToList();
        if (PickNearest(exactNorm) is Candidate matchedExact)
        {
            return matchedExact;
        }

        // Substring normalized match (e.g. "knights blade" -> "The Knight's Blade", "bakers wife" -> "Baker's Wife").
        string needle = normStripped.Length > 0 ? normStripped : normQuery;
        List<Candidate> partial = all.Where(c =>
            AreaObjects.NormalizeNoun(c.Name).Contains(needle, StringComparison.OrdinalIgnoreCase)
            || AreaObjects.NormalizeNoun(c.Id).Contains(needle, StringComparison.OrdinalIgnoreCase)
            || (c.Target is not null && c.Target.Aliases.Any(a => AreaObjects.NormalizeNoun(a).Contains(needle, StringComparison.OrdinalIgnoreCase)))).ToList();
        return PickNearest(partial);
    }

    /// <summary>Executes <c>use</c>, <c>open</c>, <c>pick</c>, <c>disarm</c>, or <c>talk</c> against a 3D world target.</summary>
    public static void Execute(
        CampaignRunner runner,
        string verb,
        string? targetToken,
        string? itemToken,
        int? memberIdx,
        DiceRoller dice,
        List<PlayFact> facts,
        string? rawArgs = null)
    {
        if (!ContinuousWorldDomain.IsActive(runner.State))
        {
            facts.Add(new RefusedFact("not in a continuous 3D area."));
            return;
        }

        Definition area = runner.State.Area;
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        ContinuousAreaConfig config = ContinuousAreaConfig.Read(area);
        ContinuousReticleConfig reticle = config.Reticle ?? ContinuousReticleConfig.Default;
        WorldInteractionState state = WorldInteractionDomain.StateOf(runner.State.Domains);
        ISpatialSession? session = runner.SpatialBackend is not null ? runner.Continuous.SyncPlaceCollision(area, out _) : null;
        SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);

        List<Candidate> all = CollectCandidates(runner, area, config, reticle, state, includeUndiscoveredSecrets: false);
        Candidate? target = null;
        WorldTargetSummary? summary = null;

        if (!string.IsNullOrWhiteSpace(targetToken))
        {
            target = MatchCandidate(runner, area, all, targetToken, eye, pose.Yaw, pose.Pitch, reticle, session);
            if (target is not null)
            {
                summary = Measure(runner, area, target, eye, pose.Yaw, pose.Pitch, reticle, session, focused: false);
            }

            // Two-argument `use <item> on <target>`: only a locked/keyed in-reach 3D interactable consumes itemToken
            // directly here; everything else (carried item-on-item, area.objects, systemic rules) falls through cleanly
            // before failing or matching a floor item (#11980).
            if (string.Equals(verb, "use", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(itemToken))
            {
                bool handlesKeyedInteractable = target is not null
                    && summary is not null
                    && summary.InSight
                    && summary.InReach
                    && target.FloorPickup is null
                    && (target.Locked || (target.AuthoredIndex is not null && target.Json.TryGetProperty("key", out _)));
                if (!handlesKeyedInteractable
                    && TryFallbackToSystemicOrAreaObject(
                        runner,
                        area,
                        verb,
                        targetToken,
                        itemToken,
                        rawArgs,
                        dice,
                        facts,
                        reportNearMiss: target is null || target.FloorPickup is not null))
                {
                    return;
                }
            }

            if (target is null)
            {
                if (verb is "open" or "use" or "pick"
                    && Facings.TryParse(targetToken, out Facing doorFacing))
                {
                    // Directional `open|use|pick <facing>` in a continuous 3D area resolves through measured
                    // door candidates (enforcing 3D reach and sight, never bypassing height to 2D grid cells).
                    AreaEdge canonicalEdge = new AreaEdge(runner.State.X, runner.State.Y, doorFacing).Canonical;
                    Candidate? edgeDoor = area.Json.TryGetProperty("map", out _)
                        ? all.FirstOrDefault(c => c.MapDoorEdge is AreaEdge me && me == canonicalEdge)
                        : null;
                    if (edgeDoor is not null)
                    {
                        target = edgeDoor;
                        summary = Measure(runner, area, edgeDoor, eye, pose.Yaw, pose.Pitch, reticle, session, focused: false);
                    }
                    else
                    {
                        double dirYaw = doorFacing switch
                        {
                            Facing.North => 0.0,
                            Facing.East => 90.0,
                            Facing.South => 180.0,
                            _ => -90.0,
                        };
                        var directionalDoor = all
                            .Where(c => c.Kind.Equals("door", StringComparison.OrdinalIgnoreCase) || c.DoorId is not null || c.MapDoorEdge is not null)
                            .Select(c => (Candidate: c, Summary: Measure(runner, area, c, eye, dirYaw, 0.0, reticle, session, focused: false)))
                            .Where(e => e.Summary.YawDelta <= 60.0)
                            .OrderByDescending(e => e.Summary.InReach && e.Summary.InSight)
                            .ThenByDescending(e => e.Summary.InReach)
                            .ThenBy(e => e.Summary.Distance)
                            .ThenBy(e => e.Candidate.Id, StringComparer.Ordinal)
                            .FirstOrDefault();
                        if (directionalDoor.Candidate is not null)
                        {
                            target = directionalDoor.Candidate;
                            summary = directionalDoor.Summary;
                        }
                        else
                        {
                            facts.Add(new RefusedFact($"there is no closed door to the {Facings.Name(doorFacing)}."));
                            return;
                        }
                    }
                }
                else if (verb == "talk" && Facings.TryParse(targetToken, out Facing talkFacing))
                {
                    // Directional `talk <facing>` in a continuous 3D area uses the same 3D reach & LOS eligibility.
                    double dirYaw = talkFacing switch
                    {
                        Facing.North => 0.0,
                        Facing.East => 90.0,
                        Facing.South => 180.0,
                        _ => -90.0,
                    };
                    var directional = all
                        .Where(c => c.Kind == "npc")
                        .Select(c => (Candidate: c, Summary: Measure(runner, area, c, eye, dirYaw, 0.0, reticle, session, focused: false)))
                        .Where(e => e.Summary.InReach && e.Summary.YawDelta <= 60.0)
                        .OrderByDescending(e => e.Summary.InSight)
                        .ThenBy(e => e.Summary.Distance)
                        .ThenBy(e => e.Candidate.Id, StringComparer.Ordinal)
                        .FirstOrDefault();
                    if (directional.Candidate is not null)
                    {
                        target = directional.Candidate;
                        summary = directional.Summary;
                    }
                    else
                    {
                        facts.Add(new RefusedFact($"there is no one to the {Facings.Name(talkFacing)} to talk to."));
                        return;
                    }
                }
                else
                {
                    if (TryFallbackToSystemicOrAreaObject(runner, area, verb, targetToken, itemToken, rawArgs, dice, facts, reportNearMiss: true))
                    {
                        return;
                    }

                    facts.Add(new RefusedFact($"there is no 3D target '{targetToken}' here."));
                    return;
                }
            }

            // A distant floor item should never shadow an in-reach area.objects entry or carried item.
            if (target.FloorPickup is not null
                && !summary!.InReach
                && TryFallbackToSystemicOrAreaObject(runner, area, verb, targetToken, itemToken, rawArgs, dice, facts, reportNearMiss: false))
            {
                return;
            }
        }
        else
        {
            Evaluation eval = Evaluate(runner);
            WorldTargetSummary? pick = eval.Focused;
            if (pick is null)
            {
                // Before failing on a distant/occluded contextual candidate behind a doorway,
                // check if an adjacent closed area.map door lies directly in front of the party's look direction
                // AND satisfies 3D reach & sight through its measured candidate (never bypassing height).
                if (area.Json.TryGetProperty("map", out _)
                    && verb is "open" or "use" or "pick"
                    && TryAdjacentClosedMapDoorFacing(runner, area, pose.Yaw, out Facing doorFacing))
                {
                    AreaEdge canonicalEdge = new AreaEdge(runner.State.X, runner.State.Y, doorFacing).Canonical;
                    Candidate? edgeDoor = all.FirstOrDefault(c => c.MapDoorEdge is AreaEdge me && me == canonicalEdge);
                    if (edgeDoor is not null)
                    {
                        WorldTargetSummary edgeSummary = Measure(runner, area, edgeDoor, eye, pose.Yaw, pose.Pitch, reticle, session, focused: false);
                        if (edgeSummary.InReach && edgeSummary.InSight)
                        {
                            target = edgeDoor;
                            summary = edgeSummary;
                        }
                    }
                }

                if (target is null && verb == "talk")
                {
                    // Bare `talk` in a continuous 3D area uses the same 3D reach & LOS eligibility (no 2D grid cell bypass).
                    var nearbyNpcs = all
                        .Where(c => c.Kind == "npc")
                        .Select(c => (Candidate: c, Summary: Measure(runner, area, c, eye, pose.Yaw, pose.Pitch, reticle, session, focused: false)))
                        .Where(e => e.Summary.InReach)
                        .OrderByDescending(e => e.Summary.InSight)
                        .ThenBy(e => e.Summary.Distance)
                        .ThenBy(e => e.Candidate.Id, StringComparer.Ordinal)
                        .ToList();
                    var visibleNpc = nearbyNpcs.FirstOrDefault(e => e.Summary.InSight);
                    if (visibleNpc.Candidate is not null)
                    {
                        target = visibleNpc.Candidate;
                        summary = visibleNpc.Summary;
                    }
                    else if (nearbyNpcs.Count > 0)
                    {
                        Candidate blocked = nearbyNpcs[0].Candidate;
                        facts.Add(new RefusedFact($"{blocked.Name} ({blocked.Id}) is blocked from view."));
                        return;
                    }
                    else
                    {
                        facts.Add(new RefusedFact("there is no one in reach to talk to."));
                        return;
                    }
                }
                else if (target is null)
                {
                    // Default interactive play: empty-space unqualified `use` (`E`) is a silent no-op and never
                    // surfaces distant/occluded targets behind walls. Verbose mode (--verbose / journal.verbose)
                    // restores diagnostic refusals for CLI and AI playtesters (#11875).
                    if (!runner.VerboseFeedback)
                    {
                        return;
                    }

                    pick = eval.Context;
                }
            }

            if (target is null)
            {
                if (pick is null)
                {
                    facts.Add(new RefusedFact($"there is nothing in reticle focus to {verb}."));
                    return;
                }

                target = all.First(c => (!string.IsNullOrWhiteSpace(pick.Place)
                        && c.Target is not null
                        && string.Equals(c.Target.Place, pick.Place, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(c.Id, pick.Id, StringComparison.Ordinal));
                summary = pick;
            }
        }

        // Enforce 3D LOS and reach!
        if (!summary!.InSight)
        {
            facts.Add(new RefusedFact($"{target.Name} ({target.Id}) is blocked from view."));
            return;
        }

        if (!summary.InReach)
        {
            facts.Add(new RefusedFact(string.Create(
                CultureInfo.InvariantCulture,
                $"{target.Name} ({target.Id}) is out of reach ({summary.Distance:F2}u away; reach {summary.Reach:F2}u).")));
            return;
        }

        // 1. Tactical corpses delegate straight to TacticalWorld.LootCorpse!
        if (target.IsCorpse)
        {
            TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
            CampaignContext ctx = new(runner, dice, facts);
            if (TacticalWorld.Open(ctx, tactics.Now(runner.State.Clock)) is TacticalWorld tw)
            {
                string? refused = tw.LootCorpse(target.Id);
                if (refused is not null)
                {
                    facts.Add(new RefusedFact(refused));
                }
            }

            return;
        }

        // 1e. Floor item pickups dropped/tossed into continuous 3D world (#11876).
        if (target.FloorPickup is FloorItem floorStack)
        {
            if (verb is not ("use" or "take" or "open" or "pick"))
            {
                facts.Add(new RefusedFact($"try `use` to pick up {target.Name}."));
                return;
            }

            runner.Puzzles.TakeSpecificFloorItem(floorStack, dice, facts);
            return;
        }

        // 1e2. Runtime 3D dropped pickups.
        if (target.DroppedPickup is DroppedPickup dropped)
        {
            if (verb is not ("use" or "take" or "open" or "pick"))
            {
                facts.Add(new RefusedFact($"try `use` to pick up {target.Name}."));
                return;
            }

            if (!TryStowIntoPartyPack(runner, dropped.Copy, out string? refusal))
            {
                facts.Add(new RefusedFact(refusal ?? "The party's packs are full."));
                return;
            }

            int idx = state.DroppedPickups.IndexOf(dropped);
            if (idx >= 0)
            {
                state.DroppedPickups.RemoveAt(idx);
                runner.State.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
                facts.Add(new WorldInteractionFact(area.QualifiedId, dropped.Id, dropped.Name, "pickup", "collect", $"Picked up {dropped.Name}."));
            }

            return;
        }

        // 1e3. Active area.objects in continuous 3D areas (delegated after 3D LOS and reach checks above).
        if (target.AreaObjectId is string areaObjId)
        {
            string? objRawArgs = !string.IsNullOrWhiteSpace(itemToken)
                ? $"{itemToken.Trim()} on {areaObjId}"
                : null;
            if (TryFallbackToSystemicOrAreaObject(runner, area, verb, areaObjId, itemToken, objRawArgs, dice, facts, reportNearMiss: true))
            {
                return;
            }

            facts.Add(new RefusedFact($"you can't {verb} {target.Name} ({target.Id})."));
            return;
        }

        // 1e4. Custom/SDK-registered spatial targets (for example Beacons): dispatch through the systemic verb engine
        // using the target's canonical opaque place rather than falling through to a generic "activated" fact.
        if (target.AuthoredIndex is null
            && target.DoorId is null
            && target.SwitchId is null
            && target.MapDoorEdge is null
            && target.AreaActor is null
            && !target.IsTacticalNpc
            && !target.IsCorpse
            && target.FloorPickup is null
            && target.DroppedPickup is null
            && target.AreaObjectId is null
            && target.DownedCompanionIndex is null
            && target.Target is WorldTarget sdkTarget)
        {
            string sysArgs = !string.IsNullOrWhiteSpace(itemToken)
                ? $"{itemToken.Trim()} on {sdkTarget.Place}"
                : sdkTarget.Place;
            if (Systemic.SystemicDomain.TryDispatch(runner, verb, sysArgs, dice) is List<PlayFact> sdkFacts)
            {
                facts.AddRange(sdkFacts);
                runner.PartyStatus.EnsureEmptyPartyWipeFallback(area, dice, facts);
                return;
            }

            facts.Add(new RefusedFact($"you can't {verb} {target.Name} ({target.Id})."));
            return;
        }

        // 1d. Downed party-backed 3D companion body: revive via `use` / `revive`.
        if (target.DownedCompanionIndex is int compIdx && compIdx >= 0 && compIdx < runner.State.Party.Count)
        {
            if (verb is not ("use" or "revive" or "open"))
            {
                facts.Add(new RefusedFact($"try `use` to revive {target.Name}."));
                return;
            }

            Character downed = runner.State.Party[compIdx];
            Definition primaryTrack = runner.Rules.OfType(DefinitionTypes.Track).First();
            if (downed.Tracks.TryGetValue(primaryTrack.Id, out TrackValue? track))
            {
                decimal max = track.Max ?? 10m;
                decimal revived = Math.Max(1m, Math.Ceiling(max * 0.25m));
                if (track.Current < revived)
                {
                    track.Current = Math.Min(max, revived);
                }
            }

            if (runner.State.Domains.Find(TacticsDomain.Section) is TacticsState tState)
            {
                tState.VisualVersion++;
            }

            facts.Add(new WorldInteractionFact(area.QualifiedId, target.Id, downed.Name, "companion", "revive", $"Revived {downed.Name}."));
            facts.Add(new TextFact($"Revived {downed.Name}."));
            return;
        }

        // 1c. Auto-discovered area.map edge doors (in voxels / edge_walls continuous areas).
        if (target.MapDoorEdge is AreaEdge mapDoorEdge)
        {
            if (verb is "open" or "use" or "pick" or "force")
            {
                runner.Doors.OpenEdge(mapDoorEdge, verb == "use" ? "open" : verb, dice, facts);
                runner.Continuous.SyncPlaceCollision(area, out _);
            }
            else
            {
                facts.Add(new RefusedFact($"cannot {verb} {target.Name}."));
            }

            return;
        }

        // 1b-actors. Standard area.actors NPCs in continuous 3D areas (e.g. towns/overworlds).
        if (target.AreaActor is ActiveActor areaActor)
        {
            string normalizedActorVerb = verb.ToLowerInvariant();
            if (normalizedActorVerb is not ("talk" or "use"))
            {
                facts.Add(new RefusedFact($"you can't {verb} {areaActor.Name} ({areaActor.Id}); try `talk` or `use`."));
                return;
            }

            if (areaActor.Event is null)
            {
                facts.Add(new RefusedFact($"{areaActor.Name} has nothing to say."));
                return;
            }

            runner.Chain.Run(areaActor.Event, dice, facts);
            return;
        }

        // 1b. Interactive non-hostile tactical bodies (wandering/patrolling townsfolk & NPCs).
        if (target.IsTacticalNpc)
        {
            string normalizedNpcVerb = verb.ToLowerInvariant();
            if (normalizedNpcVerb is not ("talk" or "use"))
            {
                facts.Add(new RefusedFact($"you can't {verb} {target.Name} ({target.Id}); try `talk` or `use`."));
                return;
            }

            if (runner.State.Domains.Find(TacticsDomain.Section) is TacticsState tState
                && tState.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, TacticalBody>? areaBodies)
                && areaBodies.TryGetValue(target.Id, out TacticalBody? npcBody))
            {
                double bx = npcBody.WorldX ?? (npcBody.X + 0.5);
                double by = npcBody.WorldY ?? (npcBody.Y + 0.5);
                double bz = npcBody.WorldZ ?? runner.Grid.GroundAt(area, bx, by);
                double dx = pose.X - bx;
                double dy = pose.Y - by;
                if ((dx * dx) + (dy * dy) > 1e-6)
                {
                    double faceYaw = ContinuousAreaConfig.NormalizeYaw(Math.Atan2(dx, -dy) * (180.0 / Math.PI));
                    npcBody.SetWorldPose(bx, by, bz, faceYaw);
                }

                if (npcBody.Mind is BehaviorMind mind)
                {
                    long pauseEnd = runner.State.Clock.ElapsedMs + 2500L;
                    mind.WanderGoal = null;
                    mind.WanderPaused = true;
                    if (mind.WanderUntilMs < pauseEnd)
                    {
                        mind.WanderUntilMs = pauseEnd;
                    }
                }
            }

            facts.Add(new WorldInteractionFact(area.QualifiedId, target.Id, target.Name, "npc", normalizedNpcVerb, target.Label));
            if (target.TacticalInteractEvent is Definition evtDef)
            {
                runner.Chain.Run(evtDef, dice, facts);
            }

            return;
        }

        string normalizedVerb = verb.ToLowerInvariant();

        // 2. Talk verb!
        if (normalizedVerb == "talk")
        {
            if (!target.Kind.Equals("npc", StringComparison.OrdinalIgnoreCase))
            {
                facts.Add(new RefusedFact($"{target.Name} ({target.Id}) is not someone you can talk to."));
                return;
            }

            RunEventOrText(runner, area, target, "talk", dice, facts);
            return;
        }

        // 3. Disarm trap verb!
        if (normalizedVerb == "disarm")
        {
            if (!target.Trapped || target.AuthoredIndex is null || !target.Json.TryGetProperty("trap", out JsonElement trapEl))
            {
                facts.Add(new RefusedFact($"{target.Name} ({target.Id}) has no armed trap to disarm."));
                return;
            }

            string trapPath = $"$.interactables[{target.AuthoredIndex.Value}].trap";
            if (!trapEl.TryGetProperty("disarm_check", out _))
            {
                facts.Add(new RefusedFact($"{target.Name} ({target.Id})'s trap has no disarm check."));
                return;
            }

            Definition disarmCheck = runner.Rules.Reference(area, $"{trapPath}.disarm_check");
            if (runner.State.Party.Count == 0)
            {
                facts.Add(new RefusedFact($"Disarming {target.Name} ({target.Id}) needs a party member to attempt the {disarmCheck.Name} check."));
                return;
            }

            (_, _, CheckResult disarmResult) = RollPartyCheck(runner, disarmCheck, memberIdx, dice, facts);
            if (disarmResult.Success)
            {
                state.DisarmedTraps.Add(WorldInteractionState.Key(area.QualifiedId, target.Id));
                facts.Add(new WorldTrapFact(area.QualifiedId, target.Id, target.Name, Disarmed: true));
                facts.Add(new WorldInteractionFact(area.QualifiedId, target.Id, target.Name, target.Kind, "disarm", "trap disarmed"));
            }
            else
            {
                SpringTrap(runner, area, target, trapEl, trapPath, state, dice, facts);
            }

            return;
        }

        // 4. Pick lock verb!
        if (normalizedVerb == "pick")
        {
            if (!target.Locked)
            {
                facts.Add(new TextFact($"{target.Name} ({target.Id}) is already unlocked."));
                return;
            }

            if (target.AuthoredIndex is null || !target.Json.TryGetProperty("lock_check", out _))
            {
                facts.Add(new RefusedFact($"{target.Name} ({target.Id}) cannot be lockpicked."));
                return;
            }

            Definition lockCheck = runner.Rules.Reference(area, $"$.interactables[{target.AuthoredIndex.Value}].lock_check");
            if (runner.State.Party.Count == 0)
            {
                facts.Add(new RefusedFact($"Picking the lock on {target.Name} ({target.Id}) needs a party member to attempt the {lockCheck.Name} check."));
                return;
            }

            (_, _, CheckResult pickResult) = RollPartyCheck(runner, lockCheck, memberIdx, dice, facts);
            if (pickResult.Success)
            {
                state.Unlocked.Add(WorldInteractionState.Key(area.QualifiedId, target.Id));
                facts.Add(new WorldInteractionFact(area.QualifiedId, target.Id, target.Name, target.Kind, "pick", "unlocked"));
            }
            else
            {
                facts.Add(new RefusedFact($"failed to pick the lock on {target.Name} ({target.Id})."));
            }

            return;
        }

        // 5. Open / Use!
        if (target.Kind.Equals("npc", StringComparison.OrdinalIgnoreCase))
        {
            RunEventOrText(runner, area, target, "talk", dice, facts);
            return;
        }

        bool isContainer = target.Kind is "chest" or "container";
        if (target.Opened && (isContainer || target.Once))
        {
            facts.Add(new TextFact($"{target.Name} ({target.Id}) has already been {(isContainer ? "opened" : "used")}."));
            return;
        }

        // Check lock!
        if (target.Locked)
        {
            if (!TryUnlockWithKey(runner, area, target, itemToken, state, facts))
            {
                List<string> hints = [];
                if (target.AuthoredIndex is not null && target.Json.TryGetProperty("key", out _))
                {
                    Definition keyDef = runner.Rules.Reference(area, $"$.interactables[{target.AuthoredIndex.Value}].key");
                    hints.Add($"requires {keyDef.Name}");
                }

                if (target.AuthoredIndex is not null && target.Json.TryGetProperty("lock_check", out _))
                {
                    hints.Add($"try `pick {target.Id}`");
                }

                string suffix = hints.Count > 0 ? $" ({string.Join("; ", hints)})" : "";
                facts.Add(new RefusedFact($"{target.Name} ({target.Id}) is locked{suffix}."));
                return;
            }
        }

        // Check armed trap!
        if (target.Trapped && target.AuthoredIndex is int tIdx && target.Json.TryGetProperty("trap", out JsonElement armedTrap))
        {
            SpringTrap(runner, area, target, armedTrap, $"$.interactables[{tIdx}].trap", state, dice, facts);
            if (runner.State.Ended)
            {
                return;
            }
        }

        // Perform door / switch / container / fixture effects!
        List<string> outcomes = [];
        if (!string.IsNullOrWhiteSpace(target.DoorId) && PlaceMeshDomain.HasPlaceMesh(area))
        {
            string doorAction = normalizedVerb == "open" ? "open" : "toggle";
            if (PlaceMeshDomain.SetDoor(runner, area, target.DoorId, doorAction, instant: false, facts))
            {
                outcomes.Add($"door {doorAction}");
            }
        }

        if (!string.IsNullOrWhiteSpace(target.SwitchId) && PlaceMeshDomain.HasPlaceMesh(area))
        {
            CompiledPlaceMesh pmMesh = runner.Continuous.PlaceMeshOf(area);
            PlaceMeshAreaState pmArea = PlaceMeshDomain.StateOf(runner.State.Domains).Area(area.QualifiedId);
            bool defaultHidden = pmMesh.Switches.TryGetValue(target.SwitchId, out PlaceSwitchDef? swDef) && swDef.StartsHidden;
            bool curHidden = pmArea.Switches.TryGetValue(target.SwitchId, out PlaceSwitchState? sw) && sw.Hidden.HasValue
                ? sw.Hidden.Value
                : defaultHidden;
            PlaceMeshDomain.SetSwitch(runner, area, target.SwitchId, visible: curHidden, solid: curHidden, material: null, facts);
            outcomes.Add("switch toggled");
        }

        if (target.AuthoredIndex is int aIdx)
        {
            string basePath = $"$.interactables[{aIdx}]";
            if (target.Json.TryGetProperty("loot_table", out _))
            {
                Definition table = runner.Rules.Reference(area, $"{basePath}.loot_table");
                runner.Loot.RollLootTables([table], dice, facts);
                outcomes.Add("looted");
            }

            if (target.Json.TryGetProperty("currency", out _) && target.Json.TryGetProperty("amount", out _))
            {
                Definition currency = runner.Rules.Reference(area, $"{basePath}.currency");
                decimal amount = CampaignRunner.Located(area, $"{basePath}.amount", () => runner.Evaluate(area, $"{basePath}.amount", dice).Number);
                amount = runner.Loot.ScaleCurrency("corpse", currency, amount, dice, facts);
                if (amount > 0 && runner.State.Party.Count > 0)
                {
                    CurrencyLedger.CreditSplit(runner.State.Party, currency.Id, amount);
                    facts.Add(new TreasureFact(currency, amount, []));
                    outcomes.Add($"+{amount} {currency.Name}");
                }
            }

            if (target.Json.TryGetProperty("items", out JsonElement itemsEl))
            {
                List<string> gained = [];
                for (int i = 0; i < itemsEl.GetArrayLength(); i++)
                {
                    Definition itemDef = runner.Rules.Reference(area, $"{basePath}.items[{i}]");
                    ItemCopy copy = new(itemDef);
                    runner.Packs.Stow(runner.State, copy);
                    gained.Add(copy.DisplayName);
                }

                if (gained.Count > 0)
                {
                    facts.Add(new TreasureFact(null, 0, gained));
                    outcomes.Add($"gained {string.Join(", ", gained)}");
                }
            }

            if (target.Json.TryGetProperty("set", out JsonElement setEl))
            {
                foreach (JsonProperty entry in setEl.EnumerateObject())
                {
                    string valPath = $"{basePath}.set.{entry.Name}";
                    Definition variable = runner.Rules.Reference(area, valPath);
                    Value val = CampaignRunner.Located(area, valPath, () => runner.Evaluate(area, valPath, dice));
                    runner.SetVariable(variable, val, facts);
                }

                outcomes.Add("state updated");
            }
        }

        if (isContainer || target.Once)
        {
            state.Opened.Add(WorldInteractionState.Key(area.QualifiedId, target.Id));
        }

        string outcomeText = outcomes.Count > 0 ? string.Join(", ", outcomes) : "activated";
        facts.Add(new WorldInteractionFact(area.QualifiedId, target.Id, target.Name, target.Kind, normalizedVerb, outcomeText));
        RunEventOrText(runner, area, target, normalizedVerb, dice, facts, emitFact: false);
    }

    internal static List<Candidate> CollectCandidates(
        CampaignRunner runner,
        Definition area,
        ContinuousAreaConfig config,
        ContinuousReticleConfig reticle,
        WorldInteractionState state,
        bool includeUndiscoveredSecrets)
    {
        List<Candidate> result = [];
        HashSet<string> boundDoors = new(StringComparer.OrdinalIgnoreCase);
        CampaignContext targetCtx = new(runner, null, []);
        Dictionary<string, WorldTarget> spatialByPlace = new(StringComparer.OrdinalIgnoreCase);
        foreach (WorldTarget wt in runner.Rules.Domains.EnumerateSpatialTargets(targetCtx, area.QualifiedId))
        {
            spatialByPlace.TryAdd(wt.Place, wt);
        }

        WorldTarget? LookupTarget(string placeKey) =>
            spatialByPlace.TryGetValue(placeKey, out WorldTarget? wt)
                ? wt
                : runner.Rules.Domains.ResolveTarget(targetCtx, placeKey);

        if (area.Json.TryGetProperty("interactables", out JsonElement listEl))
        {
            int idx = 0;
            foreach (JsonElement item in listEl.EnumerateArray())
            {
                string path = $"$.interactables[{idx}]";
                int currentIdx = idx++;
                if (item.TryGetProperty("when", out _) && !EvalInteractableWhen(runner, area, $"{path}.when"))
                {
                    continue;
                }

                string id = item.GetProperty("id").GetString()!;
                bool autoCollect = item.TryGetProperty("auto_collect", out JsonElement acEl) && acEl.GetBoolean();
                bool opened = state.IsOpened(area.QualifiedId, id);
                if (autoCollect)
                {
                    if (opened)
                    {
                        continue;
                    }

                    bool explicitPrompt = item.TryGetProperty("prompt", out JsonElement promptEl) && promptEl.GetBoolean();
                    if (!explicitPrompt)
                    {
                        continue;
                    }
                }
                else if (item.TryGetProperty("prompt", out JsonElement promptEl) && !promptEl.GetBoolean())
                {
                    continue;
                }

                bool isSecret = item.TryGetProperty("perception", out _);
                if (isSecret && !includeUndiscoveredSecrets && !state.IsSecretDiscovered(area.QualifiedId, id))
                {
                    continue;
                }

                string name = item.GetProperty("name").GetString()!;
                string kind = item.TryGetProperty("kind", out JsonElement kEl) ? kEl.GetString()! : "fixture";
                SpatialVec3 pos = ReadPos(item.GetProperty("pos"));
                double aimZ = pos.Z;
                if (item.TryGetProperty("sprite", out _) || item.TryGetProperty("height", out _))
                {
                    double baseHeight = item.TryGetProperty("height", out JsonElement hEl)
                        ? hEl.GetDouble()
                        : item.TryGetProperty("sprite", out _)
                            && runner.Rules.TryReference(area, $"{path}.sprite") is Definition spriteAsset
                            && spriteAsset.Json.TryGetProperty("height", out JsonElement ahEl)
                            ? ahEl.GetDouble()
                            : 0.75;
                    double scale = item.TryGetProperty("scale", out JsonElement scEl) ? scEl.GetDouble() : 1.0;
                    aimZ = pos.Z + (Math.Max(0.05, baseHeight * scale) * 0.5);
                }

                double radius = item.TryGetProperty("radius", out JsonElement radEl) ? radEl.GetDouble() : 0.5;
                double reach = item.TryGetProperty("reach", out JsonElement rEl) ? rEl.GetDouble() : reticle.Reach;
                bool sight = !item.TryGetProperty("sight", out JsonElement sEl) || sEl.GetBoolean();
                string? doorId = item.TryGetProperty("door", out JsonElement dEl) ? dEl.GetString() : null;
                string? switchId = item.TryGetProperty("switch", out JsonElement swEl) ? swEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(doorId))
                {
                    boundDoors.Add(doorId);
                }

                bool authoredLocked = item.TryGetProperty("locked", out JsonElement lEl) && lEl.GetBoolean();
                bool locked = authoredLocked && !state.IsUnlocked(area.QualifiedId, id);
                bool hasTrap = item.TryGetProperty("trap", out _);
                bool trapped = hasTrap && !state.IsTrapDisarmed(area.QualifiedId, id);
                bool once = item.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean();
                string label = item.TryGetProperty("label", out JsonElement lblEl) && !string.IsNullOrWhiteSpace(lblEl.GetString())
                    ? lblEl.GetString()!
                    : DefaultLabel(kind, name);
                string? desc = item.TryGetProperty("description", out JsonElement descEl) ? descEl.GetString() : null;
                WorldTarget? wt = LookupTarget(WorldInteractionTargetProvider.InteractablePlace(area.QualifiedId, id));
                double targetHeight = wt?.Extents is (_, _, double eh) ? eh : radius * 2.0;

                result.Add(new Candidate(
                    id, name, kind, pos.X, pos.Y, aimZ, radius, reach, sight,
                    label, desc, doorId, switchId, locked, trapped, opened, once,
                    currentIdx, item, IsCorpse: false, IsAutoDoor: false,
                    Target: wt,
                    Height: targetHeight));
            }
        }

        // Auto-discover place_mesh doors not already bound by an authored interactable.
        if (PlaceMeshDomain.HasPlaceMesh(area))
        {
            CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);
            PlaceMeshAreaState pmArea = PlaceMeshDomain.StateOf(runner.State.Domains).Area(area.QualifiedId);
            foreach (PlaceDoorDef door in mesh.Doors.Values)
            {
                if (boundDoors.Contains(door.Id))
                {
                    continue;
                }

                if (!TryDoorBoundsTales(mesh, door, pmArea, out SpatialVec3 center, out double radius, out _, out _, out double doorHeight))
                {
                    continue;
                }

                WorldTarget? doorTarget = LookupTarget(WorldInteractionTargetProvider.DoorPlace(area.QualifiedId, door.Id));
                result.Add(new Candidate(
                    door.Id,
                    $"Door ({door.Id})",
                    "door",
                    center.X, center.Y, center.Z,
                    Math.Max(0.4, radius),
                    reticle.Reach,
                    RequiresSight: true,
                    Label: $"Open {door.Id}",
                    Description: null,
                    DoorId: door.Id,
                    SwitchId: null,
                    Locked: false,
                    Trapped: false,
                    Opened: false,
                    Once: false,
                    AuthoredIndex: null,
                    Json: default,
                    IsCorpse: false,
                    IsAutoDoor: true,
                    Target: doorTarget,
                    Height: doorHeight));
            }
        }

        // Auto-discover closed area.map edge doors (voxels / edge_walls continuous areas) so the reticle
        // focuses and labels them directly and occluded targets behind a closed door cannot shadow them.
        if (area.Json.TryGetProperty("map", out _))
        {
            AreaMap map = runner.Grid.Map(area);
            AreaVoxels? voxels = area.Json.TryGetProperty("voxels", out _)
                ? AreaVoxels.Read(area, "", map.Width, map.Height)
                : null;
            HashSet<AreaEdge> seenEdges = [];
            for (int cy = 0; cy < map.Height; cy++)
            {
                for (int cx = 0; cx < map.Width; cx++)
                {
                    Facing[] dirs = (cx == map.Width - 1, cy == map.Height - 1) switch
                    {
                        (true, true) => [Facing.North, Facing.West, Facing.South, Facing.East],
                        (true, false) => [Facing.North, Facing.West, Facing.East],
                        (false, true) => [Facing.North, Facing.West, Facing.South],
                        _ => [Facing.North, Facing.West],
                    };
                    foreach (Facing dir in dirs)
                    {
                        AreaEdge canonical = new AreaEdge(cx, cy, dir).Canonical;
                        if (!seenEdges.Add(canonical))
                        {
                            continue;
                        }

                        Edge edge = runner.Grid.BaseEdgeFor(area, map, canonical.X, canonical.Y, canonical.Facing);
                        string edgeKey = runner.State.EdgeKey(area, canonical);
                        bool isDoor = edge == Edge.Door
                            || (edge == Edge.Secret && runner.State.FoundSecrets.Contains(edgeKey));
                        if (!isDoor || runner.State.OpenedDoors.Contains(edgeKey))
                        {
                            continue;
                        }

                        (string? descId, bool doorLocked, bool doorTrapped, string? keyName) = runner.Doors.DescribeEdge(area, canonical);
                        string id = descId ?? $"map_door_{canonical.X}_{canonical.Y}_{Facings.Name(canonical.Facing)}";
                        if (boundDoors.Contains(id))
                        {
                            continue;
                        }

                        double floorZ = voxels is not null
                            ? (double)voxels.At(canonical.X, canonical.Y).Floor / voxels.Resolution
                            : 0.0;
                        double doorHeight = voxels is not null
                            ? (double)voxels.DoorHeight / voxels.Resolution
                            : 1.8;
                        double centerZ = floorZ + Math.Min(config.EyeHeight, doorHeight * 0.5);
                        (double dx, double dy) = canonical.Facing switch
                        {
                            Facing.North => (canonical.X + 0.5, (double)canonical.Y),
                            Facing.South => (canonical.X + 0.5, canonical.Y + 1.0),
                            Facing.West => ((double)canonical.X, canonical.Y + 0.5),
                            _ => (canonical.X + 1.0, canonical.Y + 0.5),
                        };

                        string name = descId is not null ? $"Door ({descId})" : "Door";
                        string label = doorLocked
                            ? (keyName is not null ? $"Locked (requires {keyName})" : "Locked")
                            : (descId is not null ? $"Open {descId}" : "Open Door");
                        WorldTarget? mapDoorTarget = LookupTarget(WorldInteractionTargetProvider.DoorPlace(area.QualifiedId, id));
                        result.Add(new Candidate(
                            id,
                            name,
                            "door",
                            dx, dy, centerZ,
                            Radius: 0.5,
                            Reach: reticle.Reach,
                            RequiresSight: true,
                            Label: label,
                            Description: null,
                            DoorId: descId,
                            SwitchId: null,
                            Locked: doorLocked,
                            Trapped: doorTrapped,
                            Opened: false,
                            Once: false,
                            AuthoredIndex: null,
                            Json: default,
                            IsCorpse: false,
                            IsAutoDoor: true,
                            MapDoorEdge: canonical,
                            Target: mapDoorTarget,
                            Height: doorHeight));
                    }
                }
            }
        }

        // Auto-discover searchable tactics corpses in this area.
        if (runner.State.Domains.Find(TacticsDomain.Section) is TacticsState tactics)
        {
            foreach (TacticalCorpse corpse in tactics.Corpses)
            {
                if (!string.Equals(corpse.Area, area.QualifiedId, StringComparison.Ordinal))
                {
                    continue;
                }

                WorldTarget? corpseTarget = LookupTarget($"corpse:{area.QualifiedId}@{corpse.Id}");
                result.Add(new Candidate(
                    corpse.Id,
                    corpse.Name,
                    "corpse",
                    corpse.X, corpse.Y, corpse.Z,
                    0.6,
                    reticle.Reach,
                    RequiresSight: true,
                    Label: $"Loot {corpse.Name}",
                    Description: null,
                    DoorId: null,
                    SwitchId: null,
                    Locked: false,
                    Trapped: false,
                    Opened: false,
                    Once: true,
                    AuthoredIndex: null,
                    Json: default,
                    IsCorpse: true,
                    IsAutoDoor: false,
                    Target: corpseTarget,
                    Height: 0.5));
            }

            // Auto-discover non-hostile interactive tactical bodies (townsfolk / wandering NPCs with scene/event).
            if (TacticsArea.Find(runner.Rules, area.QualifiedId) is TacticsArea tacticsArea
                && tactics.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, TacticalBody>? areaBodies))
            {
                string partyFaction = tacticsArea.Party?.Faction ?? "party";
                foreach (TacticalBody body in areaBodies.Values)
                {
                    if (tacticsArea.ResolvePlacement(body.Id, tactics, runner.State.Party) is not BodyPlacement placement
                        || placement.Party)
                    {
                        continue;
                    }

                    // Auto-discover downed party-backed 3D companions so the leader can revive them with [E]/use.
                    if (placement.CompanionPartyIndex is int compIdx
                        && compIdx >= 0
                        && compIdx < runner.State.Party.Count
                        && DefeatedRule.Holds(runner.Rules, runner.State.Party[compIdx]))
                    {
                        Character fallen = runner.State.Party[compIdx];
                        double cx = body.WorldX ?? (body.X + 0.5);
                        double cy = body.WorldY ?? (body.Y + 0.5);
                        double cz = (body.WorldZ ?? runner.Grid.GroundAt(area, cx, cy)) + 0.45;
                        WorldTarget? compTarget = LookupTarget(Conditions.EntityPlace.PartyMember(compIdx).Key);
                        result.Add(new Candidate(
                            body.Id,
                            fallen.Name,
                            "companion",
                            cx, cy, cz,
                            Math.Max(0.45, placement.Radius),
                            reticle.Reach,
                            RequiresSight: true,
                            Label: $"Revive {fallen.Name}",
                            Description: $"{fallen.Name} is down.",
                            DoorId: null,
                            SwitchId: null,
                            Locked: false,
                            Trapped: false,
                            Opened: false,
                            Once: false,
                            AuthoredIndex: null,
                            Json: default,
                            IsCorpse: false,
                            IsAutoDoor: false,
                            DownedCompanionIndex: compIdx,
                            Target: compTarget,
                            Height: Math.Max(0.6, placement.Height * 0.5)));
                        continue;
                    }

                    if (placement.InteractEvent is null || body.Provoked)
                    {
                        continue;
                    }

                    bool hostileToParty = tacticsArea.Factions.TryGetValue(placement.Faction, out FactionRule? rule)
                        && rule.HostileTo.Contains(partyFaction);
                    if (hostileToParty)
                    {
                        continue;
                    }

                    double bx = body.WorldX ?? (body.X + 0.5);
                    double by = body.WorldY ?? (body.Y + 0.5);
                    double bz = (body.WorldZ ?? runner.Grid.GroundAt(area, bx, by)) + (placement.Height * 0.5);
                    string label = !string.IsNullOrWhiteSpace(placement.InteractLabel)
                        ? placement.InteractLabel!
                        : $"Talk to {placement.Name}";

                    WorldTarget? bodyTarget = LookupTarget($"body:{area.QualifiedId}@{body.Id}");
                    result.Add(new Candidate(
                        body.Id,
                        placement.Name,
                        "npc",
                        bx, by, bz,
                        Math.Max(0.45, placement.Radius),
                        placement.InteractReach ?? reticle.Reach,
                        RequiresSight: true,
                        Label: label,
                        Description: null,
                        DoorId: null,
                        SwitchId: null,
                        Locked: false,
                        Trapped: false,
                        Opened: false,
                        Once: false,
                        AuthoredIndex: null,
                        Json: default,
                        IsCorpse: false,
                        IsAutoDoor: false,
                        IsTacticalNpc: true,
                        TacticalInteractEvent: placement.InteractEvent,
                        Target: bodyTarget,
                        Height: placement.Height));
                }
            }
        }

        // 5b. Standard area.actors NPCs present in this continuous area (so `talk`, `use`, and reticle discovery work).
        HashSet<string> existingIds = new(result.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
        double actorReach = Math.Max(reticle.Reach, 2.75);
        foreach (ActiveActor actor in runner.Actors.InArea(area))
        {
            if (existingIds.Contains(actor.Id))
            {
                continue;
            }

            WorldTarget? actorTarget = LookupTarget(Conditions.EntityPlace.AreaActor(area.QualifiedId, actor.Id).Key);
            (double ax, double ay, double azBase) = Systemic.CoreTargetHelpers.ResolveActorWorldPose(runner, area, actor.Id, actor.X, actor.Y);
            double az = azBase + 0.9;
            result.Add(new Candidate(
                actor.Id,
                actor.Name,
                "npc",
                ax, ay, az,
                Radius: 0.45,
                Reach: actorReach,
                RequiresSight: true,
                Label: $"Talk to {actor.Name}",
                Description: null,
                DoorId: null,
                SwitchId: null,
                Locked: false,
                Trapped: false,
                Opened: false,
                Once: false,
                AuthoredIndex: null,
                Json: default,
                IsCorpse: false,
                IsAutoDoor: false,
                AreaActor: actor,
                Target: actorTarget,
                Height: 1.8));
            existingIds.Add(actor.Id);
        }

        // 5c. Active area.objects in continuous 3D areas (shared with AreaObjectTargetProvider at their real 3D poses).
        if (area.Json.TryGetProperty("objects", out JsonElement areaObjsEl) && areaObjsEl.ValueKind == JsonValueKind.Array)
        {
            int objIdx = 0;
            foreach (JsonElement obj in areaObjsEl.EnumerateArray())
            {
                string objPath = $"$.objects[{objIdx}]";
                objIdx++;
                if (obj.TryGetProperty("when", out _) && !runner.IsTrue(area, $"{objPath}.when"))
                {
                    continue;
                }

                string oid = obj.GetProperty("id").GetString()!;
                if (existingIds.Contains(oid) || runner.AreaObjects.IsObjectConcealed(area, oid, obj))
                {
                    continue;
                }

                string objKey = Systemic.StimulusEngine.ObjectKey(area.QualifiedId, oid);
                runner.State.Features.ObjectStates.TryGetValue(objKey, out WorldObjectState? objState);
                if (objState?.Removed == true)
                {
                    continue;
                }

                int ox = objState?.X ?? obj.GetProperty("at")[0].GetInt32();
                int oy = objState?.Y ?? obj.GetProperty("at")[1].GetInt32();
                (double wx, double wy, double wz, double rad, double h) = Systemic.CoreTargetHelpers.ResolveObjectWorldPose(runner, area, obj, objState, ox, oy);
                string oName = obj.GetProperty("name").GetString()!;
                string oKind = obj.TryGetProperty("kind", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.String
                    ? okEl.GetString()!
                    : "object";
                string? oDesc = obj.TryGetProperty("description", out JsonElement odEl) && odEl.ValueKind == JsonValueKind.String
                    ? odEl.GetString()
                    : null;
                WorldTarget? objTarget = LookupTarget(Conditions.EntityPlace.AreaObject(area.QualifiedId, oid).Key);
                result.Add(new Candidate(
                    oid,
                    oName,
                    oKind,
                    wx, wy, wz + (h * 0.5),
                    Radius: rad,
                    Reach: reticle.Reach,
                    RequiresSight: true,
                    Label: DefaultLabel(oKind, oName),
                    Description: oDesc,
                    DoorId: null,
                    SwitchId: null,
                    Locked: false,
                    Trapped: false,
                    Opened: false,
                    Once: false,
                    AuthoredIndex: null,
                    Json: default,
                    IsCorpse: false,
                    IsAutoDoor: false,
                    AreaObjectId: oid,
                    Target: objTarget,
                    Height: h));
                existingIds.Add(oid);
            }
        }

        foreach (DynamicWorldObject dyn in runner.State.Features.DynamicObjects.Values)
        {
            if (!string.Equals(dyn.AreaId, area.QualifiedId, StringComparison.Ordinal) || existingIds.Contains(dyn.Id))
            {
                continue;
            }

            double wx = dyn.X + (dyn.Width * 0.5);
            double wy = dyn.Y + (dyn.Height * 0.5);
            double wz = runner.World.Ground(new WorldPoint(area.QualifiedId, wx, wy));
            double rad = Math.Max(0.35, Math.Max(dyn.Width, dyn.Height) * 0.45);
            WorldTarget? dynTarget = LookupTarget(Conditions.EntityPlace.AreaObject(area.QualifiedId, dyn.Id).Key);
            result.Add(new Candidate(
                dyn.Id,
                dyn.Name,
                dyn.Kind,
                wx, wy, wz + 0.45,
                Radius: rad,
                Reach: reticle.Reach,
                RequiresSight: true,
                Label: DefaultLabel(dyn.Kind, dyn.Name),
                Description: null,
                DoorId: null,
                SwitchId: null,
                Locked: false,
                Trapped: false,
                Opened: false,
                Once: false,
                AuthoredIndex: null,
                Json: default,
                IsCorpse: false,
                IsAutoDoor: false,
                AreaObjectId: dyn.Id,
                Target: dynTarget,
                Height: 0.9));
            existingIds.Add(dyn.Id);
        }

        // 5d. Runtime 3D dropped pickups in this area.
        foreach (DroppedPickup dropped in state.DroppedPickups)
        {
            if (!string.Equals(dropped.AreaId, area.QualifiedId, StringComparison.Ordinal) || existingIds.Contains(dropped.Id))
            {
                continue;
            }

            WorldTarget? dropTarget = LookupTarget(WorldInteractionTargetProvider.PickupPlace(area.QualifiedId, dropped.Id));
            result.Add(new Candidate(
                dropped.Id,
                dropped.Name,
                "pickup",
                dropped.X, dropped.Y, dropped.Z + 0.18,
                Radius: 0.35,
                Reach: reticle.Reach,
                RequiresSight: true,
                Label: $"Take {dropped.Name}",
                Description: null,
                DoorId: null,
                SwitchId: null,
                Locked: false,
                Trapped: false,
                Opened: false,
                Once: false,
                AuthoredIndex: null,
                Json: default,
                IsCorpse: false,
                IsAutoDoor: false,
                DroppedPickup: dropped,
                Target: dropTarget,
                Height: 0.36));
            existingIds.Add(dropped.Id);
        }

        // 6. Dropped/tossed continuous 3D floor item stacks (#11876).
        IReadOnlyList<FloorItem> floorItems = runner.Puzzles.FloorItemsInArea(area);
        Dictionary<(int X, int Y), int> cellFloorCounts = [];
        for (int fi = 0; fi < floorItems.Count; fi++)
        {
            FloorItem stack = floorItems[fi];
            int cellIdx = cellFloorCounts.GetValueOrDefault((stack.X, stack.Y));
            cellFloorCounts[(stack.X, stack.Y)] = cellIdx + 1;
            WorldTarget? floorTarget = LookupTarget(Conditions.EntityPlace.FloorItem(area.QualifiedId, stack.X, stack.Y, cellIdx).Key);
            double fx = stack.WorldX ?? (stack.X + 0.5);
            double fy = stack.WorldY ?? (stack.Y + 0.5);
            double fz = (stack.WorldZ ?? runner.Grid.GroundAt(area, fx, fy)) + 0.18;
            string itemLabel = stack.Count > 1
                ? $"Take {stack.Copy.DisplayName} x{stack.Count}"
                : $"Take {stack.Copy.DisplayName}";
            result.Add(new Candidate(
                $"floor_item_{fi}",
                stack.Copy.DisplayName,
                "pickup",
                fx, fy, fz,
                Radius: 0.35,
                Reach: reticle.Reach,
                RequiresSight: true,
                Label: itemLabel,
                Description: null,
                DoorId: null,
                SwitchId: null,
                Locked: false,
                Trapped: false,
                Opened: false,
                Once: false,
                AuthoredIndex: null,
                Json: default,
                IsCorpse: false,
                IsAutoDoor: false,
                FloorPickup: stack,
                Target: floorTarget,
                Height: 0.36));
        }

        // 7. Remaining spatial WorldTargets registered by SDK/domain IWorldTargetProviders (for example SDK-only Beacons).
        HashSet<string> emittedPlaces = new(
            result.Where(c => c.Target is not null).Select(c => c.Target!.Place),
            StringComparer.OrdinalIgnoreCase);
        foreach (WorldTarget wt in spatialByPlace.Values)
        {
            if (wt.Concealed)
            {
                continue;
            }

            string localId = string.IsNullOrWhiteSpace(wt.LocalId) ? wt.Place : wt.LocalId;
            if (wt.Position is not WorldPoint pos || emittedPlaces.Contains(wt.Place) || existingIds.Contains(localId))
            {
                continue;
            }

            // Steps 1-6 already filter built-in places (including hidden secrets, auto-collect pickups, hostile bodies, and doors);
            // step 7 surfaces remaining domain/SDK-registered spatial targets (for example SDK-only Beacons).
            if (string.Equals(wt.Kind, "party", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("interactable:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("door:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("place_door:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("place_switch:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("actor:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("tactics:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("body:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("bodymember:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("object:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("floor:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("pickup:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("corpseitem:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("party:", StringComparison.OrdinalIgnoreCase)
                || wt.Place.StartsWith("tile:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            double rad = 0.4;
            double height = 1.0;
            result.Add(new Candidate(
                localId,
                wt.Name,
                wt.Kind,
                pos.X, pos.Y, pos.Z + (height * 0.5),
                Radius: rad,
                Reach: reticle.Reach,
                RequiresSight: true,
                Label: DefaultLabel(wt.Kind, wt.Name),
                Description: null,
                DoorId: null,
                SwitchId: null,
                Locked: false,
                Trapped: false,
                Opened: false,
                Once: false,
                AuthoredIndex: null,
                Json: default,
                IsCorpse: false,
                IsAutoDoor: false,
                Target: wt,
                Height: height));
            emittedPlaces.Add(wt.Place);
            existingIds.Add(localId);
        }

        return result;
    }

    internal static bool TryDoorBoundsTales(
        CompiledPlaceMesh mesh,
        PlaceDoorDef door,
        PlaceMeshAreaState pmArea,
        out SpatialVec3 centerTales,
        out double halfRadius) =>
        TryDoorBoundsTales(mesh, door, pmArea, out centerTales, out halfRadius, out _, out _, out _);

    internal static bool TryDoorBoundsTales(
        CompiledPlaceMesh mesh,
        PlaceDoorDef door,
        PlaceMeshAreaState pmArea,
        out SpatialVec3 centerTales,
        out double halfRadius,
        out double halfX,
        out double halfY,
        out double height)
    {
        double progress = pmArea.Doors.TryGetValue(door.Id, out PlaceDoorState? ds)
            ? ds.Progress
            : (door.StartsOpen ? 1.0 : 0.0);
        double offsetFactor = door.RestOpen ? (progress - 1.0) : progress;

        Vector3 min = new(float.PositiveInfinity);
        Vector3 max = new(float.NegativeInfinity);
        bool any = false;
        foreach (CompiledPlaceMeshPart part in mesh.Parts)
        {
            if (!string.Equals(part.DoorId, door.Id, StringComparison.Ordinal))
            {
                continue;
            }

            Vector3[] verts = part.DisplacedPositions(offsetFactor);
            for (int i = 0; i < verts.Length; i++)
            {
                min = Vector3.Min(min, verts[i]);
                max = Vector3.Max(max, verts[i]);
                any = true;
            }
        }

        if (!any)
        {
            centerTales = default;
            halfRadius = 0.5;
            halfX = 0.5;
            halfY = 0.5;
            height = 1.8;
            return false;
        }

        Vector3 mid = (min + max) * 0.5f;
        Vector3 ext = (max - min) * 0.5f;
        // Engine (X, Y-up, Z-south) -> Tales (X, Y-south, Z-up).
        centerTales = new SpatialVec3(mid.X, mid.Z, mid.Y);
        halfX = ext.X;
        halfY = ext.Z;
        height = ext.Y * 2.0;
        halfRadius = Math.Max(0.3, Math.Min(1.5, Math.Max(ext.X, ext.Z)));
        return true;
    }

    private static WorldTarget FallbackTargetOf(string areaId, Candidate c)
    {
        double height = c.Height ?? (c.Radius * 2.0);
        bool hasSurface = c.DoorId is not null
            || c.MapDoorEdge is not null
            || c.SwitchId is not null
            || string.Equals(c.Kind, "door", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Kind, "switch", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Kind, "lever", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Kind, "button", StringComparison.OrdinalIgnoreCase);
        double? surfaceMargin = hasSurface
            ? SurfaceMarginFor(c.Kind, hasDoor: c.DoorId is not null || c.MapDoorEdge is not null, hasSwitch: c.SwitchId is not null, c.Radius)
            : null;
        return new WorldTarget
        {
            Place = c.Id,
            Name = c.Name,
            Kind = c.Kind,
            DisplayToken = c.Id,
            LocalId = c.Id,
            AreaId = areaId,
            Position = new WorldPoint(areaId, c.X, c.Y, c.Z),
            Extents = (c.Radius, c.Radius, height),
            PositionIsCenter = true,
            SurfaceMargin = surfaceMargin,
            Tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        };
    }

    private static WorldTargetSummary Measure(
        CampaignRunner runner,
        Definition area,
        Candidate c,
        SpatialVec3 eye,
        double yaw,
        double pitch,
        ContinuousReticleConfig reticle,
        ISpatialSession? session,
        bool focused)
    {
        WorldTarget effectiveTarget = c.Target ?? FallbackTargetOf(area.QualifiedId, c);
        ContinuousSpatialTargeting.TargetBounds bounds = ContinuousSpatialTargeting.BoundsOf(effectiveTarget);
        double effDist = ContinuousSpatialTargeting.DistanceToTarget(eye, effectiveTarget);

        double dx = bounds.Center.X - eye.X;
        double dy = bounds.Center.Y - eye.Y;
        double aimZ = Math.Clamp(eye.Z, bounds.Min.Z, bounds.Max.Z);
        double dz = aimZ - eye.Z;
        double hDist = Math.Sqrt((dx * dx) + (dy * dy));

        double targetYaw = hDist > 1e-4 ? Math.Atan2(dx, -dy) * (180.0 / Math.PI) : yaw;
        double yawDelta = Math.Abs(NormalizeSignedDegrees(targetYaw - yaw));
        double elevDeg = Math.Atan2(dz, Math.Max(0.05, hDist)) * (180.0 / Math.PI);
        double pitchDelta = Math.Abs(elevDeg - pitch);

        bool inCone = hDist < 0.15
            || (effDist <= 0.4 && yawDelta <= 85.0)
            || (yawDelta <= reticle.ConeAngle && pitchDelta <= reticle.ElevationTolerance);
        bool inReach = effDist <= c.Reach + 1e-6;
        bool inSight = !c.RequiresSight || ContinuousSpatialTargeting.HasSight(runner, area, eye, effectiveTarget, session);
        bool acquirable = !IsSpent(c) && inCone && inReach && inSight;

        return new WorldTargetSummary(
            c.Id, c.Name, c.Kind, bounds.Center.X, bounds.Center.Y, bounds.Center.Z,
            effDist, c.Reach, yawDelta, pitchDelta,
            inCone, inReach, inSight, acquirable, focused,
            c.Locked, c.Trapped, c.Opened, c.Label,
            Place: c.Target?.Place);
    }

    /// <summary>Whether <paramref name="eye"/> sees candidate <paramref name="c"/> of <paramref name="area"/> as targeting does: up to its own surface (a door's slab doesn't hide it).</summary>
    internal static bool InSightOf(CampaignRunner runner, Definition area, SpatialVec3 eye, Candidate c)
    {
        WorldTarget effectiveTarget = c.Target ?? FallbackTargetOf(area.QualifiedId, c);
        return ContinuousSpatialTargeting.HasSight(runner, area, eye, effectiveTarget);
    }

    private static bool IsSpent(Candidate c) =>
        c.Opened && (c.Once || c.Kind is "chest" or "container");

    internal static double SurfaceMarginFor(string kind, bool hasDoor, bool hasSwitch, double targetRadius)
    {
        if (hasDoor || string.Equals(kind, "door", StringComparison.OrdinalIgnoreCase))
        {
            return Math.Min(targetRadius, 0.6) + 0.1;
        }

        if (hasSwitch
            || string.Equals(kind, "switch", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "lever", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "button", StringComparison.OrdinalIgnoreCase))
        {
            return 0.25;
        }

        // Non-solid interactables (chests, pickups, fixtures, corpses, NPCs) have no collision mesh of
        // their own in the spatial session, so allow only a tiny floor/surface epsilon around their center
        // and never pull back across an intervening closed door or wall slab.
        return 0.12;
    }

    internal static bool HasLineOfSight(
        ISpatialSession? session,
        SpatialVec3 fromTales,
        SpatialVec3 toTales,
        double targetRadius,
        double? surfaceMargin = null)
    {
        if (session is null)
        {
            return true;
        }

        double totalDist = Distance3D(fromTales, toTales);
        if (totalDist <= 1e-4)
        {
            return true;
        }

        // Engine spatial queries use (X-east, Y-up, Z-south), whereas Tales 3D coords are (X-east, Y-south, Z-up).
        SpatialVec3 fromEngine = new(fromTales.X, fromTales.Z, fromTales.Y);
        SpatialVec3 toEngine = new(toTales.X, toTales.Z, toTales.Y);
        SpatialSegmentHit hit = session.CastSegment(fromEngine, toEngine);
        if (!hit.Hit)
        {
            return true;
        }

        double margin = surfaceMargin ?? Math.Min(targetRadius, 0.12);
        return hit.Distance >= totalDist - margin;
    }

    private static bool TryPassivePerception(CampaignRunner runner, JsonElement percEl, out string? discoverer)
    {
        discoverer = null;
        if (!percEl.TryGetProperty("min_stat", out JsonElement statEl) || !percEl.TryGetProperty("threshold", out JsonElement threshEl))
        {
            return false;
        }

        string statId = statEl.GetString()!;
        decimal threshold = threshEl.GetDecimal();
        foreach (Character member in runner.State.Party)
        {
            if (IsDown(runner.Rules, member))
            {
                continue;
            }

            decimal value = ReadCharacterStat(runner.Rules, member, statId);
            if (value >= threshold)
            {
                discoverer = member.Name;
                return true;
            }
        }

        return false;
    }

    private static bool IsDown(RuleSet rules, Character member) =>
        DefeatedRule.Holds(rules, member);

    private static decimal ReadCharacterStat(RuleSet rules, Character member, string statId)
    {
        if (member.Attributes.TryGetValue(statId, out decimal attrVal))
        {
            return attrVal;
        }

        foreach (SheetStat stat in CharacterSheet.Stats(rules, member))
        {
            if (string.Equals(stat.Id, statId, StringComparison.Ordinal) && stat.Value is { Type: ExprType.Number } num)
            {
                return num.Number;
            }
        }

        return 0m;
    }

    private static void RevealSecret(
        CampaignRunner runner,
        Definition area,
        string id,
        JsonElement item,
        string percPath,
        string method,
        string? discoverer,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        WorldInteractionState state = WorldInteractionDomain.StateOf(runner.State.Domains);
        if (!state.DiscoveredSecrets.Add(WorldInteractionState.Key(area.QualifiedId, id)))
        {
            return;
        }

        string name = item.GetProperty("name").GetString()!;
        facts.Add(new WorldSecretFoundFact(area.QualifiedId, id, name, method, discoverer));
        if (item.TryGetProperty("perception", out JsonElement percEl))
        {
            if (percEl.TryGetProperty("discover_text", out JsonElement dtEl) && !string.IsNullOrWhiteSpace(dtEl.GetString()))
            {
                facts.Add(new TextFact(dtEl.GetString()!));
            }

            if (percEl.TryGetProperty("on_discover", out _))
            {
                Definition evt = runner.Rules.Reference(area, $"{percPath}.on_discover");
                runner.Chain.Run(evt, dice, facts);
            }
        }
    }

    private static bool TryUnlockWithKey(
        CampaignRunner runner,
        Definition area,
        Candidate target,
        string? itemToken,
        WorldInteractionState state,
        List<PlayFact> facts)
    {
        if (target.AuthoredIndex is null || !target.Json.TryGetProperty("key", out _))
        {
            return false;
        }

        Definition keyDef = runner.Rules.Reference(area, $"$.interactables[{target.AuthoredIndex.Value}].key");
        if (!string.IsNullOrWhiteSpace(itemToken)
            && !keyDef.Id.Equals(itemToken, StringComparison.OrdinalIgnoreCase)
            && !keyDef.QualifiedId.Equals(itemToken, StringComparison.OrdinalIgnoreCase)
            && !keyDef.Name.Equals(itemToken, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (runner.State.CarriedItems.Count(carried => carried == keyDef) <= 0)
        {
            return false;
        }

        bool consume = target.Json.TryGetProperty("consume_key", out JsonElement cEl) && cEl.GetBoolean();
        if (consume)
        {
            runner.Items.Holdings().First(held => held.Item == keyDef).Take();
        }

        state.Unlocked.Add(WorldInteractionState.Key(area.QualifiedId, target.Id));
        facts.Add(new TextFact($"Unlocked {target.Name} with {keyDef.Name}."));
        return true;
    }

    private static void SpringTrap(
        CampaignRunner runner,
        Definition area,
        Candidate target,
        JsonElement trapEl,
        string trapPath,
        WorldInteractionState state,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        state.DisarmedTraps.Add(WorldInteractionState.Key(area.QualifiedId, target.Id));
        facts.Add(new WorldTrapFact(area.QualifiedId, target.Id, target.Name, Disarmed: false));
        if (trapEl.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrWhiteSpace(textEl.GetString()))
        {
            facts.Add(new TextFact(textEl.GetString()!));
        }

        if (trapEl.TryGetProperty("operations", out JsonElement opsEl))
        {
            string mode = trapEl.TryGetProperty("member", out JsonElement mEl) ? mEl.GetString()! : "leader";
            List<(int MemberNumber, Character Actor)> affected = SelectTrapTargets(runner, mode, dice);
            foreach ((int memberNumber, Character member) in affected)
            {
                runner.Operations.Apply(area, $"{trapPath}.operations", opsEl, member, memberNumber, dice, facts, durationDays: null);
            }

            runner.PartyStatus.EnsureEmptyPartyWipeFallback(area, dice, facts);
        }

        if (trapEl.TryGetProperty("event", out _))
        {
            Definition evt = runner.Rules.Reference(area, $"{trapPath}.event");
            runner.Chain.Run(evt, dice, facts);
        }
    }

    private static List<(int MemberNumber, Character Actor)> SelectTrapTargets(CampaignRunner runner, string mode, DiceRoller dice)
    {
        List<(int MemberNumber, Character Actor)> living = [];
        for (int i = 0; i < runner.State.Party.Count; i++)
        {
            if (!IsDown(runner.Rules, runner.State.Party[i]))
            {
                living.Add((i + 1, runner.State.Party[i]));
            }
        }

        if (living.Count == 0)
        {
            return [];
        }

        return mode switch
        {
            "party" => living,
            "random" => [living[(int)dice.Roll(1, living.Count) - 1]],
            _ => [living[0]],
        };
    }

    private static (int MemberNumber, Character Actor, CheckResult Result) RollPartyCheck(
        CampaignRunner runner,
        Definition check,
        int? memberIdx,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        int chosen = 0;
        if (memberIdx is int idx && idx >= 0 && idx < runner.State.Party.Count)
        {
            chosen = idx;
        }
        else
        {
            // Pick the living member with the highest relevant skill/attribute if declared, else leader.
            string? skillId = check.Json.TryGetProperty("skill", out JsonElement skEl) ? skEl.GetString() : null;
            string? attrId = check.Json.TryGetProperty("attribute", out JsonElement atEl) ? atEl.GetString() : null;
            string? key = skillId ?? attrId;
            decimal bestVal = decimal.MinValue;
            for (int i = 0; i < runner.State.Party.Count; i++)
            {
                if (IsDown(runner.Rules, runner.State.Party[i]))
                {
                    continue;
                }

                decimal val = key is not null ? ReadCharacterStat(runner.Rules, runner.State.Party[i], key) : 0m;
                if (val > bestVal)
                {
                    bestVal = val;
                    chosen = i;
                }
            }
        }

        Character actor = runner.State.Party[chosen];
        Evaluator evaluator = new(runner.Rules, dice);
        int before = dice.Rolls.Count;
        CheckResult result = CampaignRunner.Located(check, "$", () => evaluator.Check(check, actor.ToCreature(), null));
        facts.Add(new SceneCheckFact(chosen + 1, actor.Name, check.Name, result)
        {
            Rolls = dice.Rolls.Skip(before).ToList(),
        });
        if (check.Json.TryGetProperty("skill", out JsonElement practiceSkill))
        {
            runner.PartyStatus.RecordSkillPractice(actor, practiceSkill.GetString()!, result.Success, dice, facts);
        }

        return (chosen + 1, actor, result);
    }

    private static void RunEventOrText(
        CampaignRunner runner,
        Definition area,
        Candidate target,
        string verb,
        DiceRoller dice,
        List<PlayFact> facts,
        bool emitFact = true)
    {
        if (emitFact)
        {
            facts.Add(new WorldInteractionFact(area.QualifiedId, target.Id, target.Name, target.Kind, verb, "interacted"));
        }

        if (target.AuthoredIndex is int idx)
        {
            string basePath = $"$.interactables[{idx}]";
            if (target.Json.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrWhiteSpace(textEl.GetString()))
            {
                facts.Add(new TextFact(textEl.GetString()!));
            }
            else if (!target.Json.TryGetProperty("event", out _) && !target.Json.TryGetProperty("scene", out _) && !string.IsNullOrWhiteSpace(target.Description))
            {
                facts.Add(new TextFact(target.Description));
            }

            if (target.Json.TryGetProperty("event", out _))
            {
                runner.Chain.Run(runner.Rules.Reference(area, $"{basePath}.event"), dice, facts);
            }
            else if (target.Json.TryGetProperty("scene", out _))
            {
                runner.Chain.Run(runner.Rules.Reference(area, $"{basePath}.scene"), dice, facts);
            }
        }
    }

    private static bool TryAdjacentClosedMapDoorFacing(CampaignRunner runner, Definition area, double yawDegrees, out Facing facing)
    {
        double norm = ((yawDegrees % 360.0) + 360.0) % 360.0;
        facing = norm switch
        {
            >= 45.0 and < 135.0 => Facing.East,
            >= 135.0 and < 225.0 => Facing.South,
            >= 225.0 and < 315.0 => Facing.West,
            _ => Facing.North,
        };
        AreaMap map = runner.Grid.Map(area);
        int x = runner.State.X;
        int y = runner.State.Y;
        if (!map.ContainsEdge(x, y, facing))
        {
            return false;
        }

        Edge edge = runner.Grid.BaseEdgeFor(area, map, x, y, facing);
        AreaEdge canonical = new AreaEdge(x, y, facing).Canonical;
        string edgeKey = runner.State.EdgeKey(area, canonical);
        bool isDoor = edge == Edge.Door
            || (edge == Edge.Secret && runner.State.FoundSecrets.Contains(edgeKey));
        return isDoor && !runner.State.OpenedDoors.Contains(edgeKey);
    }

    private static string DescribeUnreachable(WorldTargetSummary s) =>
        !s.InSight
            ? $"{s.Name} ({s.Id}) is blocked from view."
            : string.Create(CultureInfo.InvariantCulture, $"{s.Name} ({s.Id}) is out of reach ({s.Distance:F2}u away; reach {s.Reach:F2}u).");

    private static string DefaultLabel(string kind, string name) => kind.ToLowerInvariant() switch
    {
        "door" => $"Open {name}",
        "chest" or "container" => $"Open {name}",
        "npc" => $"Talk to {name}",
        "lever" => $"Pull {name}",
        "sign" => $"Read {name}",
        "well" or "fountain" => $"Drink from {name}",
        "shrine" => $"Pray at {name}",
        _ => $"Use {name}",
    };

    private static SpatialVec3 ReadPos(JsonElement arr) =>
        new(arr[0].GetDouble(), arr[1].GetDouble(), arr[2].GetDouble());

    private static double Distance3D(SpatialVec3 a, SpatialVec3 b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        double dz = a.Z - b.Z;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    private static bool TryFallbackToSystemicOrAreaObject(
        CampaignRunner runner,
        Definition area,
        string verb,
        string targetToken,
        string? itemToken,
        string? rawArgs,
        DiceRoller dice,
        List<PlayFact> facts,
        bool reportNearMiss)
    {
        string effectiveArgs = !string.IsNullOrWhiteSpace(rawArgs)
            ? rawArgs.Trim()
            : !string.IsNullOrWhiteSpace(itemToken)
                ? $"{itemToken.Trim()} on {targetToken.Trim()}"
                : targetToken.Trim();
        if (effectiveArgs.Length == 0)
        {
            return false;
        }

        string normalizedVerb = verb.Trim().ToLowerInvariant();
        if (Systemic.SystemicDomain.TryDispatch(runner, normalizedVerb, effectiveArgs, dice) is List<PlayFact> systemicFacts)
        {
            facts.AddRange(systemicFacts);
            runner.PartyStatus.EnsureEmptyPartyWipeFallback(area, dice, facts);
            return true;
        }

        string rawCommand = $"{normalizedVerb} {effectiveArgs}";
        if (InteractionDomain.IsIn(runner.Rules.Domains)
            && runner.AreaObjects.TryExecuteVerbNoun(rawCommand, dice, facts, reportNearMiss))
        {
            runner.PartyStatus.EnsureEmptyPartyWipeFallback(area, dice, facts);
            return true;
        }

        if (normalizedVerb == "use"
            && InteractionDomain.IsIn(runner.Rules.Domains)
            && runner.Interactions.TryInteract(effectiveArgs, dice, facts, quietRefusal: true))
        {
            runner.PartyStatus.EnsureEmptyPartyWipeFallback(area, dice, facts);
            return true;
        }

        if (reportNearMiss
            && Systemic.SystemicDomain.ExplainRefusal(runner, normalizedVerb, effectiveArgs) is string systemicRefusal)
        {
            facts.Add(new RefusedFact(systemicRefusal));
            return true;
        }

        return false;
    }

    internal static bool TryStowIntoPartyPack(CampaignRunner runner, ItemCopy copy, out string? refusal, int? preferredMember = null)
    {
        refusal = null;
        CampaignState state = runner.State;
        (int w, int h) = PackRules.ItemSize(copy.Item);
        int cols = runner.Packs.Columns;
        int spaces = runner.Packs.Spaces;

        if (runner.Packs.Shared)
        {
            int free = state.Inventory.FindFreeRect(w, h, cols, spaces);
            if (free < 0)
            {
                refusal = "the party pack is full.";
                return false;
            }

            Character? recipient = preferredMember is int m && m >= 1 && m <= state.Party.Count
                ? state.Party[m - 1]
                : (state.Party.Count > 0 ? state.Party[0] : null);
            if (runner.Packs.WeightRefusal(runner, recipient, copy.TotalWeight) is string overweight)
            {
                refusal = overweight;
                return false;
            }

            state.Inventory.Put(free, copy);
            return true;
        }

        if (preferredMember is int explicitMember)
        {
            if (explicitMember < 1 || explicitMember > state.Party.Count)
            {
                refusal = $"there is no party member {explicitMember}.";
                return false;
            }

            Character chosen = state.Party[explicitMember - 1];
            int free = chosen.Pack.FindFreeRect(w, h, cols, spaces);
            if (free < 0)
            {
                refusal = $"{chosen.Name}'s pack is full.";
                return false;
            }

            if (runner.Packs.WeightRefusal(runner, chosen, copy.TotalWeight) is string overweight)
            {
                refusal = overweight;
                return false;
            }

            chosen.Pack.Put(free, copy);
            return true;
        }

        string? lastWeightRefusal = null;
        foreach (Character candidate in state.Party)
        {
            int free = candidate.Pack.FindFreeRect(w, h, cols, spaces);
            if (free < 0)
            {
                continue;
            }

            if (runner.Packs.WeightRefusal(runner, candidate, copy.TotalWeight) is string overweight)
            {
                lastWeightRefusal = overweight;
                continue;
            }

            candidate.Pack.Put(free, copy);
            return true;
        }

        refusal = lastWeightRefusal ?? "every party member's pack is full.";
        return false;
    }

    private static double NormalizeSignedDegrees(double deg)
    {
        double a = deg % 360.0;
        if (a > 180.0) a -= 360.0;
        if (a < -180.0) a += 360.0;
        return a;
    }
}
