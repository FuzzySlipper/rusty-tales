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
/// containers/chests, corpses, and 3D characters.
/// </summary>
public static partial class WorldInteraction
{
    /// <summary>Something the party can look at and use here: a world target with what using it needs.</summary>
    internal sealed record Candidate(
        string Id,
        string Name,
        string Kind,
        double Reach,
        string Label,
        WorldTarget Target,
        bool RequiresSight = true,
        string? Description = null,
        string? DoorId = null,
        string? SwitchId = null,
        bool Locked = false,
        bool Trapped = false,
        bool Opened = false,
        bool Once = false,
        int? AuthoredIndex = null,
        JsonElement Json = default,
        bool IsCorpse = false,
        bool IsAutoDoor = false,
        bool IsTacticalBody = false,
        IDefinition? TacticalInteractEvent = null,
        AreaEdge? MapDoorEdge = null,
        Character? DownedCompanion = null,
        FloorItem? FloorPickup = null,
        ActiveActor? AreaActor = null,
        string? AreaObjectId = null,
        DroppedPickup? DroppedPickup = null);

    public sealed record Evaluation(
        WorldTargetSummary? Focused,
        WorldTargetSummary? Context,
        string? ContextReason,
        IReadOnlyList<WorldTargetSummary> Candidates);

    public enum InteractableVisualKind
    {
        Sprite,
        Mesh,
        Model,
        CubeObject,
    }

    public sealed record InteractableSpriteVisual(
        string Id,
        Definition Asset,
        double X,
        double Y,
        double Z,
        float Height,
        InteractableVisualKind Kind = InteractableVisualKind.Sprite,
        float Scale = 1f,
        float? YawDegrees = null,
        float SpinSpeedDegrees = 0f,
        float BobAmplitude = 0f,
        Definition? SurfaceSet = null,
        IReadOnlyDictionary<string, string>? Materials = null);

    /// <summary>
    /// Returns active authored <c>area.interactables</c> with a declared <c>sprite</c>, <c>mesh</c>, or <c>model</c>
    /// asset to render in 3D continuous areas. Automatically hides collected/opened pickups and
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
            InteractableVisualKind visualKind;
            string assetField;
            if (item.TryGetProperty("mesh", out _))
            {
                visualKind = InteractableVisualKind.Mesh;
                assetField = "mesh";
            }
            else if (item.TryGetProperty("model", out _))
            {
                visualKind = InteractableVisualKind.Model;
                assetField = "model";
            }
            else if (item.TryGetProperty("cube_object", out _))
            {
                visualKind = InteractableVisualKind.CubeObject;
                assetField = "cube_object";
            }
            else if (item.TryGetProperty("sprite", out _))
            {
                visualKind = InteractableVisualKind.Sprite;
                assetField = "sprite";
            }
            else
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

            Definition asset = runner.Rules.Reference(area, $"{path}.{assetField}");
            SpatialVec3 pos = ReadPos(item.GetProperty("pos"));
            double scale = item.TryGetProperty("scale", out JsonElement scEl) && scEl.GetDouble() > 0 ? scEl.GetDouble() : 1.0;
            double baseHeight = item.TryGetProperty("height", out JsonElement hEl) && hEl.GetDouble() > 0
                ? hEl.GetDouble()
                : visualKind == InteractableVisualKind.Model
                    && asset.Json.TryGetProperty("figure", out JsonElement figEl)
                    && figEl.TryGetProperty("height", out JsonElement fhEl)
                    && fhEl.GetDouble() > 0
                    ? fhEl.GetDouble()
                    : asset.Json.TryGetProperty("height", out JsonElement ahEl) && ahEl.GetDouble() > 0
                        ? ahEl.GetDouble()
                        : visualKind == InteractableVisualKind.Sprite ? 0.75 : 1.0;
            float height = visualKind == InteractableVisualKind.Sprite
                ? (float)Math.Max(0.05, baseHeight * scale)
                : (float)(baseHeight * scale);
            float? yawDegrees = item.TryGetProperty("yaw", out JsonElement yawEl) ? (float)yawEl.GetDouble() : null;
            float spinSpeed = item.TryGetProperty("spin_speed", out JsonElement spinEl) ? (float)spinEl.GetDouble() : 0f;
            float bob = item.TryGetProperty("bob", out JsonElement bobEl) ? (float)Math.Max(0.0, bobEl.GetDouble()) : 0f;
            Definition? surfaceSet = visualKind == InteractableVisualKind.CubeObject
                ? runner.Rules.TryReference(area, $"{path}.surfaces")
                : null;
            Dictionary<string, string>? materials = null;
            if (visualKind == InteractableVisualKind.CubeObject
                && item.TryGetProperty("materials", out JsonElement matsEl)
                && matsEl.ValueKind == JsonValueKind.Object)
            {
                materials = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty mat in matsEl.EnumerateObject())
                {
                    materials[mat.Name] = mat.Value.GetString()!;
                }
            }

            result.Add(new InteractableSpriteVisual(
                id,
                asset,
                pos.X,
                pos.Y,
                pos.Z,
                height,
                visualKind,
                (float)scale,
                yawDegrees,
                spinSpeed,
                bob,
                surfaceSet,
                materials));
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

        List<Candidate> all = CollectCandidates(runner, area, reticle, state, includeUndiscoveredSecrets: false);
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

        const double MaxOutOfReachDoorDistance = 6.0;
        List<WorldTargetSummary> summaries = evaluated
            .Where(e =>
                e.Raw.Kind != "door"
                || e.Summary.InReach
                || IsFocusedEntry(e.Raw, e.Summary, focusedId, focusedPlace)
                || e.Summary.Distance <= Math.Max(e.Raw.Reach * 2.5, MaxOutOfReachDoorDistance))
            .OrderByDescending(e => IsFocusedEntry(e.Raw, e.Summary, focusedId, focusedPlace))
            .ThenByDescending(e => e.Summary.InReach)
            .ThenByDescending(e => e.Summary.Acquirable)
            .ThenBy(e => e.Raw.Kind == "door" && !e.Summary.InReach ? 1 : 0)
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
        // No one in a fight stoops to pick things up while its turns play out.
        if (!ContinuousWorldDomain.IsActive(runner.State) || runner.State.PendingCombat is not null)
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
                        runner.Operations.ApplyWithoutParty(area, $"{path}.operations", opsEl, dice, facts);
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
                        runner.SetVariable(varDef, val, facts, area);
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

                if (!TryStowIntoPartyPack(runner, pickup.Copy, out _, out _))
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
            && all.FirstOrDefault(c => string.Equals(c.Target.Place, resolved.Place, StringComparison.OrdinalIgnoreCase)) is Candidate exactResolved)
        {
            return exactResolved;
        }

        if (all.FirstOrDefault(c => string.Equals(c.Target.Place, trimmed, StringComparison.OrdinalIgnoreCase)) is Candidate exactPlace)
        {
            return exactPlace;
        }

        if (all.FirstOrDefault(c => c.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase)) is Candidate exactId)
        {
            return exactId;
        }

        if (all.FirstOrDefault(c => c.Target.Aliases.Any(a => a.Equals(trimmed, StringComparison.OrdinalIgnoreCase))) is Candidate exactAlias)
        {
            return exactAlias;
        }

        if (PickNearest(all.Where(c => c.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase)).ToList()) is Candidate exactName)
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
            bool aliasMatch = c.Target.Aliases.Any(a =>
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
            || (c.Target.Aliases.Any(a => AreaObjects.NormalizeNoun(a).Contains(needle, StringComparison.OrdinalIgnoreCase)))).ToList();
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

        List<Candidate> all = CollectCandidates(runner, area, reticle, state, includeUndiscoveredSecrets: false);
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
                        .Where(c => c.Kind == "character")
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
                    var nearbyTalkers = all
                        .Where(c => c.Kind == "character")
                        .Select(c => (Candidate: c, Summary: Measure(runner, area, c, eye, pose.Yaw, pose.Pitch, reticle, session, focused: false)))
                        .Where(e => e.Summary.InReach)
                        .OrderByDescending(e => e.Summary.InSight)
                        .ThenBy(e => e.Summary.Distance)
                        .ThenBy(e => e.Candidate.Id, StringComparer.Ordinal)
                        .ToList();
                    var visibleTalker = nearbyTalkers.FirstOrDefault(e => e.Summary.InSight);
                    if (visibleTalker.Candidate is not null)
                    {
                        target = visibleTalker.Candidate;
                        summary = visibleTalker.Summary;
                    }
                    else if (nearbyTalkers.Count > 0)
                    {
                        Candidate blocked = nearbyTalkers[0].Candidate;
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

        // 1. Tactical corpses delegate straight to TacticalWorld.Loot.
        if (target.IsCorpse)
        {
            TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
            CampaignContext ctx = new(runner, dice, facts);
            if (TacticalWorld.Open(ctx, tactics.Now(runner.State.Clock)) is TacticalWorld tw)
            {
                string? refused = tw.Loot(target.Id);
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

            if (!TryStowIntoPartyPack(runner, dropped.Copy, out string? refusal, out _))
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
            && !target.IsTacticalBody
            && !target.IsCorpse
            && target.FloorPickup is null
            && target.DroppedPickup is null
            && target.AreaObjectId is null
            && target.DownedCompanion is null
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
        if (target.DownedCompanion is Character downed)
        {
            if (verb is not ("use" or "revive" or "open"))
            {
                facts.Add(new RefusedFact($"try `use` to revive {target.Name}."));
                return;
            }

            if (downed.Tracks.TryGetValue(DefeatedRule.CombatTrack(runner.Rules).Id, out TrackValue? track))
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

        // 1b. Someone standing in a continuous area by themselves.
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

        // 1b. Interactive non-hostile tactical bodies (wandering/patrolling townsfolk & characters).
        if (target.IsTacticalBody)
        {
            string normalizedTalkVerb = verb.ToLowerInvariant();
            if (normalizedTalkVerb is not ("talk" or "use"))
            {
                facts.Add(new RefusedFact($"you can't {verb} {target.Name} ({target.Id}); try `talk` or `use`."));
                return;
            }

            if (runner.State.Domains.Find(TacticsDomain.Section) is TacticsState tState
                && tState.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, TacticalBody>? areaBodies)
                && areaBodies.TryGetValue(target.Id, out TacticalBody? spokenTo))
            {
                double bx = spokenTo.WorldX ?? (spokenTo.X + 0.5);
                double by = spokenTo.WorldY ?? (spokenTo.Y + 0.5);
                double bz = spokenTo.WorldZ ?? runner.Grid.GroundAt(area, bx, by);
                double dx = pose.X - bx;
                double dy = pose.Y - by;
                if ((dx * dx) + (dy * dy) > 1e-6)
                {
                    double faceYaw = ContinuousAreaConfig.NormalizeYaw(Math.Atan2(dx, -dy) * (180.0 / Math.PI));
                    spokenTo.SetWorldPose(bx, by, bz, faceYaw);
                }

                if (spokenTo.Mind is BehaviorMind mind)
                {
                    long pauseEnd = runner.State.Clock.PresentMs + 2500L;
                    mind.WanderGoal = null;
                    mind.WanderPaused = true;
                    if (mind.WanderUntilMs < pauseEnd)
                    {
                        mind.WanderUntilMs = pauseEnd;
                    }
                }
            }

            facts.Add(new WorldInteractionFact(area.QualifiedId, target.Id, target.Name, "character", normalizedTalkVerb, target.Label));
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
            if (!target.Kind.Equals("character", StringComparison.OrdinalIgnoreCase))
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
        if (target.Kind.Equals("character", StringComparison.OrdinalIgnoreCase))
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
                amount = runner.Loot.ScaleCurrency("treasure", currency, amount, dice, facts);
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

    /// <summary>Place prefixes <see cref="CollectCandidates"/> turns into candidates itself, or leaves out on purpose.</summary>
    private static readonly HashSet<string> KnownPrefixes = new(
        [
            "interactable", "door", "place_door", "place_switch", "body", "tactics",
            "object", "pickup", "floor", "character", "tile",
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What the party could use in <paramref name="area"/>, whatever its distance: the targets the domains list there, with
    /// the reach, label and state that using each one needs.
    /// </summary>
    internal static List<Candidate> CollectCandidates(
        CampaignRunner runner,
        Definition area,
        ContinuousReticleConfig reticle,
        WorldInteractionState state,
        bool includeUndiscoveredSecrets)
    {
        CampaignContext context = new(runner, null, []);
        IReadOnlyList<WorldTarget> targets = runner.Rules.Domains.EnumerateSpatialTargets(context, area.QualifiedId);
        ILookup<string, WorldTarget> byPrefix = targets.ToLookup(target => WorldPlace.PrefixOf(target.Place) ?? "", StringComparer.OrdinalIgnoreCase);
        List<Candidate> result = [];
        AddInteractables(runner, area, reticle, state, byPrefix["interactable"], includeUndiscoveredSecrets, result);
        AddDoors(runner, area, reticle, byPrefix["door"], result);
        if (runner.State.Domains.Find(TacticsDomain.Section) is TacticsState tactics)
        {
            foreach (WorldTarget corpse in byPrefix["character"].Where(target => target.Kind == TacticsTargetProvider.CorpseKind && target.OwnerPayload is Systemic.ResolvedEntity { Character: Character fallen } && runner.Parties.HasBelongings(fallen)))
            {
                result.Add(new Candidate(corpse.LocalId!, corpse.Name, "corpse", reticle.Reach, $"Loot {corpse.Name}", corpse, Once: true, IsCorpse: true));
            }

            AddBodies(context, area, reticle, tactics, byPrefix["body"], result);
        }

        // An interactable, body or door that already has the ID stands for the character, object or pickup that shares it.
        HashSet<string> seen = new(result.Select(candidate => candidate.Id), StringComparer.OrdinalIgnoreCase);
        double actorReach = Math.Max(reticle.Reach, 2.75);
        Dictionary<string, ActiveActor> actors = byPrefix["character"].Any() ? ById(runner.Actors.InArea(area), actor => actor.Id) : [];
        foreach (WorldTarget target in byPrefix["character"])
        {
            if (!target.Concealed && actors.TryGetValue(target.LocalId ?? "", out ActiveActor? actor) && !TacticsDomain.IsHostileToParty(runner, actor) && seen.Add(actor.Id))
            {
                result.Add(new Candidate(actor.Id, actor.Name, "character", actorReach, $"Talk to {actor.Name}", target, AreaActor: actor));
            }
        }

        foreach (WorldTarget target in byPrefix["object"])
        {
            string id = target.LocalId!;
            if (target.Concealed || !seen.Add(id))
            {
                continue;
            }

            JsonElement json = target.OwnerPayload is Systemic.ResolvedEntity { ObjectJson: JsonElement authored } ? authored : default;
            string kind = runner.State.Features.DynamicObjects.TryGetValue(Systemic.StimulusEngine.ObjectKey(area.QualifiedId, id), out DynamicWorldObject? spawned)
                ? spawned.Kind
                : TextOf(json, "kind") ?? "object";
            result.Add(new Candidate(id, target.Name, kind, reticle.Reach, DefaultLabel(kind, target.Name), target, Description: TextOf(json, "description"), AreaObjectId: id));
        }

        Dictionary<string, DroppedPickup> drops = ById(state.DroppedPickups.Where(pickup => pickup.AreaId == area.QualifiedId), pickup => pickup.Id);
        foreach (WorldTarget target in byPrefix["pickup"])
        {
            if (drops.TryGetValue(target.LocalId ?? "", out DroppedPickup? dropped) && seen.Add(dropped.Id))
            {
                result.Add(new Candidate(dropped.Id, dropped.Name, "pickup", reticle.Reach, $"Take {dropped.Name}", target, DroppedPickup: dropped));
            }
        }

        // The provider lists the area's floor stacks in the order they are kept.
        foreach ((FloorItem stack, WorldTarget target, int index) in runner.Puzzles.FloorItemsInArea(area).Zip(byPrefix["floor"], Enumerable.Range(0, int.MaxValue)))
        {
            string name = stack.Copy.DisplayName;
            string label = stack.Count > 1 ? $"Take {name} x{stack.Count}" : $"Take {name}";
            result.Add(new Candidate($"floor_item_{index}", name, "pickup", reticle.Reach, label, target, FloorPickup: stack));
        }

        // Whatever else a domain puts in the world, such as an SDK domain's own beacons.
        foreach (WorldTarget target in targets)
        {
            string id = string.IsNullOrWhiteSpace(target.LocalId) ? target.Place : target.LocalId;
            if (!target.Concealed && target.Position is not null && !KnownPrefixes.Contains(WorldPlace.PrefixOf(target.Place) ?? "") && seen.Add(id))
            {
                result.Add(new Candidate(id, target.Name, target.Kind, reticle.Reach, DefaultLabel(target.Kind, target.Name), target));
            }
        }

        return result;
    }

    /// <summary>The first of <paramref name="things"/> with each ID.</summary>
    private static Dictionary<string, T> ById<T>(IEnumerable<T> things, Func<T, string> id)
    {
        Dictionary<string, T> byId = new(StringComparer.Ordinal);
        foreach (T thing in things)
        {
            byId.TryAdd(id(thing), thing);
        }

        return byId;
    }

    private static string? TextOf(JsonElement json, string field) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static void AddInteractables(
        CampaignRunner runner,
        Definition area,
        ContinuousReticleConfig reticle,
        WorldInteractionState state,
        IEnumerable<WorldTarget> targets,
        bool includeUndiscoveredSecrets,
        List<Candidate> result)
    {
        if (!area.Json.TryGetProperty("interactables", out JsonElement interactables))
        {
            return;
        }

        Dictionary<string, WorldTarget> byPlace = targets.ToDictionary(target => target.Place, StringComparer.Ordinal);
        int next = 0;
        foreach (JsonElement item in interactables.EnumerateArray())
        {
            int index = next++;
            string path = $"$.interactables[{index}]";
            if (item.TryGetProperty("when", out _) && !EvalInteractableWhen(runner, area, $"{path}.when"))
            {
                continue;
            }

            string id = item.GetProperty("id").GetString()!;
            bool opened = state.IsOpened(area.QualifiedId, id);
            bool? prompt = item.TryGetProperty("prompt", out JsonElement promptEl) ? promptEl.GetBoolean() : null;
            bool autoCollect = item.TryGetProperty("auto_collect", out JsonElement acEl) && acEl.GetBoolean();
            if (prompt == false || (autoCollect && (opened || prompt is null)))
            {
                continue;
            }

            if (item.TryGetProperty("perception", out _) && !includeUndiscoveredSecrets && !state.IsSecretDiscovered(area.QualifiedId, id))
            {
                continue;
            }

            string name = item.GetProperty("name").GetString()!;
            string kind = TextOf(item, "kind") ?? "fixture";
            string? label = TextOf(item, "label");
            result.Add(new Candidate(
                id,
                name,
                kind,
                item.TryGetProperty("reach", out JsonElement rEl) ? rEl.GetDouble() : reticle.Reach,
                string.IsNullOrWhiteSpace(label) ? DefaultLabel(kind, name) : label,
                // The provider leaves out one that is spent, which is still shown as opened.
                byPlace.GetValueOrDefault(WorldInteractionTargetProvider.InteractablePlace(area.QualifiedId, id))
                    ?? WorldInteractionTargetProvider.InteractableTarget(runner, area, state, item, path),
                RequiresSight: !item.TryGetProperty("sight", out JsonElement sEl) || sEl.GetBoolean(),
                Description: TextOf(item, "description"),
                DoorId: TextOf(item, "door"),
                SwitchId: TextOf(item, "switch"),
                Locked: item.TryGetProperty("locked", out JsonElement lEl) && lEl.GetBoolean() && !state.IsUnlocked(area.QualifiedId, id),
                Trapped: item.TryGetProperty("trap", out _) && !state.IsTrapDisarmed(area.QualifiedId, id),
                Opened: opened,
                Once: item.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean(),
                AuthoredIndex: index,
                Json: item));
        }
    }

    /// <summary>Doors no interactable speaks for: a place mesh's, and the closed doors on the map's edges.</summary>
    private static void AddDoors(CampaignRunner runner, Definition area, ContinuousReticleConfig reticle, IEnumerable<WorldTarget> doors, List<Candidate> result)
    {
        foreach (WorldTarget door in doors)
        {
            string local = door.LocalId!;
            if (!AreaEdge.TryParse(local, out AreaEdge edge))
            {
                result.Add(new Candidate(local, door.Name, "door", reticle.Reach, $"Open {local}", door, DoorId: local, IsAutoDoor: true));
                continue;
            }

            (string? doorId, bool locked, bool trapped, string? keyName) = runner.Doors.DescribeEdge(area, edge);
            string open = doorId is null ? "Open Door" : $"Open {doorId}";
            string shut = keyName is null ? "Locked" : $"Locked (requires {keyName})";
            result.Add(new Candidate(
                doorId ?? $"map_door_{edge.X}_{edge.Y}_{Facings.Name(edge.Facing)}",
                door.Name,
                "door",
                reticle.Reach,
                locked ? shut : open,
                door,
                DoorId: doorId,
                Locked: locked,
                Trapped: trapped,
                IsAutoDoor: true,
                MapDoorEdge: edge));
        }
    }

    /// <summary>The tactical bodies there is something to do with: a downed companion to revive, and anyone not hostile with a scene.</summary>
    private static void AddBodies(
        CampaignContext context,
        Definition area,
        ContinuousReticleConfig reticle,
        TacticsState tactics,
        IEnumerable<WorldTarget> targets,
        List<Candidate> result)
    {
        CampaignRunner runner = context.Runner;
        if (TacticsArea.Find(runner.Rules, area.QualifiedId) is not TacticsArea setup
            || !tactics.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
        {
            return;
        }

        Dictionary<string, WorldTarget> byBody = targets.ToDictionary(target => target.LocalId!, StringComparer.Ordinal);
        string partyFaction = setup.Party?.Faction ?? "party";
        foreach (TacticalBody body in bodies.Values)
        {
            if (setup.ResolvePlacement(body.Id, tactics, runner.State) is not BodyPlacement placement || placement.Party)
            {
                continue;
            }

            if (placement.CompanionId is string companionId)
            {
                if (runner.State.Party.FirstOrDefault(member => member.Id == companionId) is Character companion && DefeatedRule.Holds(runner.Rules, companion))
                {
                    string fallen = companion.Name;
                    result.Add(new Candidate(
                        body.Id,
                        fallen,
                        "companion",
                        reticle.Reach,
                        $"Revive {fallen}",
                        runner.Rules.Domains.ResolveTarget(context, Conditions.EntityPlace.Character(companion.Id).Key)!,
                        Description: $"{fallen} is down.",
                        DownedCompanion: companion));
                }

                continue;
            }

            // Where no factions are declared, everyone is an enemy by default, but may still have something to say.
            bool hostile = setup.TowardParty(body, placement, runner.State) == Attitude.Hostile
                && (setup.Factions.Count > 0 || body.Members.Values.Any(id => runner.State.Characters.AllCharacters.Find(id)?.Attitudes.Count > 0));
            if (placement.InteractEvent is null || body.Provoked || hostile || !byBody.TryGetValue(body.Id, out WorldTarget? target))
            {
                continue;
            }

            result.Add(new Candidate(
                body.Id,
                placement.Name,
                "character",
                placement.InteractReach ?? reticle.Reach,
                string.IsNullOrWhiteSpace(placement.InteractLabel) ? $"Talk to {placement.Name}" : placement.InteractLabel,
                target,
                IsTacticalBody: true,
                TacticalInteractEvent: placement.InteractEvent));
        }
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
        WorldTarget effectiveTarget = c.Target;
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
            Place: c.Target.Place);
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

        // Non-solid interactables (chests, pickups, fixtures, corpses, characters) have no collision mesh of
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
        "character" => $"Talk to {name}",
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

    /// <summary>Puts <paramref name="copy"/> where it fits in the shared pack, <paramref name="preferredMember"/>'s, or the first member's with room, and says whose hands it went through; or why it can't.</summary>
    internal static bool TryStowIntoPartyPack(CampaignRunner runner, ItemCopy copy, out string? refusal, out Character? recipient, int? preferredMember = null)
    {
        refusal = null;
        recipient = null;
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

            recipient = preferredMember is int m && m >= 1 && m <= state.Party.Count
                ? state.Party[m - 1]
                : (state.Party.Count > 0 ? state.Party[0] : null);
            if (runner.Packs.WeightRefusal(runner, recipient, copy.TotalWeight) is string overweight)
            {
                refusal = overweight;
                return false;
            }

            state.Inventory.Put(free, copy);
            runner.ItemMoves.Note(copy, "taken", recipient);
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
            recipient = chosen;
            runner.ItemMoves.Note(copy, "taken", chosen);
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
            recipient = candidate;
            runner.ItemMoves.Note(copy, "taken", candidate);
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
