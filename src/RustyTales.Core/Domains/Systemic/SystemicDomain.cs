using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains.Systemic;

/// <summary>Transient runtime state owned by <see cref="SystemicDomain"/> (derived due-time index; never persisted directly).</summary>
public sealed class SystemicRuntimeState
{
    public ConditionClockIndex ClockIndex { get; } = new();

    internal string? ClockArea { get; set; }

    public Dictionary<string, Func<InteractionHandlerContext, string?>> Handlers { get; } = new(StringComparer.Ordinal);
}

/// <summary>Dummy non-persisted state section holding the derived <see cref="ConditionClockIndex"/> per campaign session.</summary>
public sealed class SystemicRuntimeSection : StateSection<SystemicRuntimeState>
{
    public override string Id => "systemic_runtime";

    public override int Version => 1;

    public override SystemicRuntimeState Create() => new();

    public override void Write(Utf8JsonWriter writer, SystemicRuntimeState state)
    {
        // Purely derived from saved holder conditions; nothing written to save files.
    }

    public override SystemicRuntimeState Read(JsonElement json, StateReadContext context) => new();
}

/// <summary>
/// Built-in structured interaction &amp; systemic simulation domain:
/// declares <c>stimulus</c>, <c>material</c>, and <c>interaction</c>; validates Catala-style
/// <c>overrides</c>, material threshold bands, and non-creature condition modifiers; drains
/// the cross-area <see cref="ConditionClockIndex"/> as scheduled Effects work;
/// exposes the <c>systemic</c> projection slice (tile/object/item conditions)
/// and uniform CLI/UI verb commands (<c>verbs</c>, authored interaction verbs).
/// Direct stimulus delivery lives strictly on the dev/debug surface (<c>tales.deliver</c> / <see cref="DeliverStimulusDebug"/>).
/// </summary>
public sealed class SystemicDomain : ITalesDomain
{
    public static SystemicRuntimeSection Section { get; } = new();

    public static DefinitionType DeliverStimulusOp { get; } = new(
        "deliver_stimulus",
        "Delivers a declared systemic stimulus (fire, water, cold, smoke, ...) to an exact opaque EntityPlace handle (for example `worn:tale.ada:light:0`, `stash:party.1:0`, `object:area@id`, `tile:area@x,y`; location-based — re-read after moving an item) or a name/alias/`tile:x,y` token. Passing an explicit EntityPlace never falls back to name matching.",
        [
            new("stimulus", new ReferenceKind("stimulus"), true, "Declared stimulus ID (module:id)."),
            new("amount", new NumberKind(), true, "Positive raw stimulus amount before AdjustStimulus."),
            new("target", new TextKind(), true, "Exact opaque EntityPlace handle (returned by character(id).belongings, slice(\"pack\"), items_in(...), or stimulus.delivered.target_place) or target entity name/ID/`tile:x,y`."),
        ],
        """{ "op": "deliver_stimulus", "stimulus": "fire:fire", "amount": 2, "target": "worn:tale.ada:light:0" }""");

    public static DefinitionType ApplyConditionOp { get; } = new(
        "apply_systemic_condition",
        "Applies a systemic condition directly to an exact opaque EntityPlace handle (location-based; re-read after moving an item) or a name/alias/`tile:x,y` token, scheduling any periodic emissions or expiry. Passing an explicit EntityPlace never falls back to name matching.",
        [
            new("condition", new ReferenceKind("condition"), true, "Condition ID (module:id)."),
            new("target", new TextKind(), true, "Exact opaque EntityPlace handle or target entity name/ID/`tile:x,y`."),
            new("duration_ms", new NumberKind(), false, "Optional override duration in game milliseconds."),
        ],
        """{ "op": "apply_systemic_condition", "condition": "fire:burning", "target": "tile:3,4" }""");

    public static DefinitionType RemoveConditionOp { get; } = new(
        "remove_systemic_condition",
        "Removes a systemic condition from an exact opaque EntityPlace handle (location-based; re-read after moving an item) or a name/alias/`tile:x,y` token. Passing an explicit EntityPlace never falls back to name matching.",
        [
            new("condition", new ReferenceKind("condition"), true, "Condition ID (module:id)."),
            new("target", new TextKind(), true, "Exact opaque EntityPlace handle or target entity name/ID/`tile:x,y`."),
        ],
        """{ "op": "remove_systemic_condition", "condition": "fire:burning", "target": "tile:3,4" }""");

    public static ScriptRecord SystemicConditionInfo { get; } = new(
        "SystemicConditionInfo",
        "An active systemic condition on a creature, object, item, actor, or tile.",
        [
            new("id", ExprType.Text, "Condition qualified ID (module:id)."),
            new("slot", ExprType.Text, "Exclusive slot name, or null.", Nullable: true),
            new("expiry_kind", ExprType.Text, "Expiry unit: permanent, rounds, steps, days, or game_ms."),
            new("expiry_ms", ExprType.Number, "Game-clock expiry timestamp in ms when expiry_kind is game_ms, else 0."),
        ]);

    public static ScriptRecord SystemicVerbInfo { get; } = new(
        "SystemicVerbInfo",
        "An authored interaction verb rule currently applicable to a target entity.",
        [
            new("rule", ExprType.Text, "Rule ID (module:id or inline:<area>:<object>:<verb>)."),
            new("verb", ExprType.Text, "Primary verb name."),
            new("label", ExprType.Text, "Human-readable label."),
        ]);

    public static ScriptRecord ExplainMaterialInfo { get; } = new(
        "ExplainMaterialInfo",
        "Dry-run preview of one stimulus delivery's material resistance and condition outcome (no state mutation).",
        [
            new("stimulus", ExprType.Text, "Stimulus qualified ID (module:id)."),
            new("raw_amount", ExprType.Number, "Incoming raw stimulus amount."),
            new("effective_amount", ExprType.Number, "Effective amount after material/condition/equipment modifiers."),
            new("effects", ExprType.Text, "Comma-separated summary of predicted effects (e.g. apply:burning, end:burning, immune, damage:hp(2))."),
        ]);

    public static ScriptRecord ExplainInteractionInfo { get; } = new(
        "ExplainInteractionInfo",
        "Dry-run explanation of target selection, rule resolution, reach/obstruction/transmission exclusions, and material outcomes (zero state mutation, zero RNG draws).",
        [
            new("selected_place", ExprType.Text, "Resolved canonical opaque EntityPlace handle, or null if not found.", Nullable: true),
            new("selected_area", ExprType.Text, "Area ID where the selected target resides, or null.", Nullable: true),
            new("target_kind", ExprType.Text, "Resolved target kind (object, body, item, actor, beacon, pickup, corpse, ...), or null.", Nullable: true),
            new("winner", ExprType.Text, "Winning interaction rule ID, or null if excluded/unmatched.", Nullable: true),
            new("exclusion_reason", ExprType.Text, "Machine-readable exclusion code when excluded (not_found, reach, obstruction, facing, when_guard, sealed, blocked, hook_denied, no_matching_rule), or null.", Nullable: true),
            new("exclusion_detail", ExprType.Text, "Human-readable explanation of why the target or rule was excluded, or null.", Nullable: true),
            new("distance", ExprType.Number, "Measured 3D bounds or grid distance to the target, or -1 if non-spatial."),
            new("obstructed", ExprType.Boolean, "True when 3D or grid line of sight to the target is blocked."),
            new("transmission", ExprType.Text, "Container transmission decision: direct, transmitted, sealed, blocked, or hook_denied.", Nullable: true),
            ScriptField.RecordOf("material_outcomes", ExplainMaterialInfo, "Dry-run material outcomes for stimuli delivered by the winning rule.", list: true),
        ]);

    public string Id => "systemic";

    public string Description => "Structured systemic interactions: declared stimuli, materials with threshold bands and accumulation, cross-holder conditions with exclusive slots and clock emissions, and Catala-checked verb rules.";

    public static SystemicRuntimeState StateOf(DomainState state) => state.Get(Section);

    public static SystemicRuntimeState? Find(DomainState state) => state.Find(Section);

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(SystemicDefinitions.Stimulus);
        domain.DefinitionType(SystemicDefinitions.Material);
        domain.DefinitionType(SystemicDefinitions.Interaction);
        domain.StateSection(Section);

        domain.SetCheck("systemic.rules", InteractionEngine.ValidateSet);

        domain.ClockWork(new ClockWork("systemic.calendar", ClockPhase.Effects,
            context => NextClockWork(context, ClockTimeBasis.Calendar),
            context => RunClockWork(context, ClockTimeBasis.Calendar)));
        domain.ClockWork(new ClockWork("systemic.simulation", ClockPhase.Effects,
            context => NextClockWork(context, ClockTimeBasis.Simulation),
            context => RunClockWork(context, ClockTimeBasis.Simulation)));

        domain.Command(new VerbsQueryCommand());

        domain.HookPoint(SystemicHooks.InteractionHandle);
        domain.HookPoint(SystemicHooks.SystemicTransmit);
        domain.EventPoint(SystemicHooks.StimulusDelivered);
        domain.ScriptOperation(new ScriptOperation(DeliverStimulusOp, ApplyDeliverStimulusScriptOp));
        domain.ScriptOperation(new ScriptOperation(ApplyConditionOp, ApplyConditionScriptOp));
        domain.ScriptOperation(new ScriptOperation(RemoveConditionOp, RemoveConditionScriptOp));
        domain.ScriptQuery(new ScriptQuery(
            "systemic_conditions",
            "Returns active systemic conditions on an exact opaque EntityPlace handle (location-based; re-read after moving an item) or a target entity name/ID/`tile:x,y`.",
            [("target", ExprType.Text)],
            ScriptField.RecordOf("conditions", SystemicConditionInfo, "Active conditions on the target.", list: true),
            (context, args) => QuerySystemicConditions(CampaignContext.Of(context), args)));
        domain.ScriptQuery(new ScriptQuery(
            "systemic_verbs",
            "Returns authored interaction verbs currently applicable to an exact opaque EntityPlace handle or target entity name/ID/`tile:x,y` (optionally paired with a subject place or token).",
            [("target", ExprType.Text), ("subject", ExprType.Text)],
            ScriptField.RecordOf("verbs", SystemicVerbInfo, "Applicable interaction verbs.", list: true),
            (context, args) => QuerySystemicVerbs(CampaignContext.Of(context), args),
            OptionalCount: 1));
        domain.ScriptQuery(new ScriptQuery(
            "explain_interaction",
            "Dry-run explanation of targeting, rule resolution, reach/obstruction/transmission exclusions, and material outcomes without mutating state or drawing RNG.",
            [("verb", ExprType.Text), ("target", ExprType.Text), ("subject", ExprType.Text)],
            ScriptField.RecordOf("explanation", ExplainInteractionInfo, "Dry-run interaction explanation."),
            (context, args) => QueryExplainInteraction(CampaignContext.Of(context), args),
            OptionalCount: 1));

        const string systemicSliceType = "{ area: string; tiles: Array<{ x: number; y: number; conditions: Array<{ id: string; slot: string | null; values: Record<string, number> }> }>; objects: Array<{ id: string; x: number; y: number; lit: boolean | null; transformed_to: string | null; conditions: Array<{ id: string; slot: string | null; values: Record<string, number> }> }>; party: Array<{ member: number; name: string; conditions: Array<{ id: string; slot: string | null; values: Record<string, number> }> }> }";
        domain.ProjectionSlice(new ProjectionSlice("systemic", context => ProjectSystemic(CampaignContext.Of(context).Runner), systemicSliceType));

        domain.Fact("stimulus.delivered", "One stimulus delivery through the unified DeliverStimulus pipeline.");
        domain.Fact("condition.transition", "A systemic condition applied, ended, replaced, accumulated, or transformed.");
        domain.Fact("interaction.rule", "An authored interaction verb rule executed.");
    }

    private static void ApplyDeliverStimulusScriptOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string stimId = json.TryGetProperty("stimulus", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String
            ? sEl.GetString()!
            : throw new ScriptValueException("deliver_stimulus requires stimulus");
        if (!json.TryGetProperty("amount", out JsonElement aEl) || aEl.ValueKind != JsonValueKind.Number || aEl.GetDecimal() <= 0m)
        {
            throw new ScriptValueException("deliver_stimulus requires positive numeric amount");
        }

        string targetToken = json.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString()!
            : throw new ScriptValueException("deliver_stimulus requires target");
        Definition stim = campaign.Rules.Find(SystemicDefinitions.Stimulus, stimId, out _)
            ?? throw new ScriptValueException($"deliver_stimulus names unknown stimulus '{stimId}'");
        ResolvedEntity target = InteractionEngine.ResolveEntityToken(campaign.Runner, targetToken, preferInventory: false)
            ?? throw new ScriptRefusedException($"deliver_stimulus could not resolve target '{targetToken}'");

        SystemicRuntimeState runtime = StateOf(campaign.Runner.State.Domains);
        StimulusEngine.InitializeAreaConditions(campaign.Runner, campaign.Runner.State.Area, runtime.ClockIndex);
        long nowMs = StimulusEngine.CurrentGameMs(campaign.Runner);
        StimulusEngine.DeliverStimulus(campaign.Runner, stim, aEl.GetDecimal(), target.Place, null, nowMs, context.Dice, runtime.ClockIndex, campaign.FactSink);
    }

    private static void ApplyConditionScriptOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string condId = json.TryGetProperty("condition", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String
            ? cEl.GetString()!
            : throw new ScriptValueException("apply_systemic_condition requires condition");
        string targetToken = json.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString()!
            : throw new ScriptValueException("apply_systemic_condition requires target");
        Definition cond = campaign.Rules.Find(DefinitionTypes.Condition, condId, out _)
            ?? throw new ScriptValueException($"apply_systemic_condition names unknown condition '{condId}'");
        ResolvedEntity target = InteractionEngine.ResolveEntityToken(campaign.Runner, targetToken, preferInventory: false)
            ?? throw new ScriptRefusedException($"apply_systemic_condition could not resolve target '{targetToken}'");

        SystemicRuntimeState runtime = StateOf(campaign.Runner.State.Domains);
        long nowMs = StimulusEngine.CurrentGameMs(campaign.Runner);
        long? durationMs = json.TryGetProperty("duration_ms", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number
            ? (long)Math.Ceiling(Math.Max(0m, dEl.GetDecimal()))
            : null;
        if (!StimulusEngine.ApplyCondition(campaign.Runner, target.Place, cond, nowMs, durationMs, null, runtime.ClockIndex, campaign.FactSink, "script"))
        {
            throw new ScriptRefusedException($"apply_systemic_condition target '{targetToken}' does not store systemic conditions");
        }
    }

    private static void RemoveConditionScriptOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string condId = json.TryGetProperty("condition", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String
            ? cEl.GetString()!
            : throw new ScriptValueException("remove_systemic_condition requires condition");
        string targetToken = json.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString()!
            : throw new ScriptValueException("remove_systemic_condition requires target");
        Definition cond = campaign.Rules.Find(DefinitionTypes.Condition, condId, out _)
            ?? throw new ScriptValueException($"remove_systemic_condition names unknown condition '{condId}'");
        ResolvedEntity target = InteractionEngine.ResolveEntityToken(campaign.Runner, targetToken, preferInventory: false)
            ?? throw new ScriptRefusedException($"remove_systemic_condition could not resolve target '{targetToken}'");

        SystemicRuntimeState runtime = StateOf(campaign.Runner.State.Domains);
        StimulusEngine.RemoveCondition(campaign.Runner, target.Place, cond, runtime.ClockIndex, campaign.FactSink, dice: campaign.Dice);
    }

    private static ScriptArg QuerySystemicConditions(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        string targetToken = args[0].Text;
        ResolvedEntity? target = InteractionEngine.ResolveEntityToken(campaign.Runner, targetToken, preferInventory: false, allowDice: false);
        if (target is null)
        {
            return ScriptArg.Records([]);
        }

        List<IReadOnlyList<(string Name, ScriptArg Value)>> rows = [];
        foreach (ActiveCondition ac in target.Conditions.Entries)
        {
            ConditionExpiry expiry = ac.ExpiryIfReleased(campaign.Runner.Claims.Clocks);
            rows.Add(
            [
                ("id", ScriptArg.Of(ac.Condition.QualifiedId)),
                ("slot", ac.Slot is string s ? ScriptArg.Of(s) : ScriptArg.Null),
                ("expiry_kind", ScriptArg.Of(expiry.Kind is ConditionExpiryKind.GameMs or ConditionExpiryKind.SystemicGameMs ? "game_ms" : expiry.Kind.ToString().ToLowerInvariant())),
                ("expiry_ms", ScriptArg.Of(expiry.Kind is ConditionExpiryKind.GameMs or ConditionExpiryKind.SystemicGameMs ? expiry.LongValue : 0L)),
            ]);
        }

        return ScriptArg.Records(rows);
    }

    private static ScriptArg QuerySystemicVerbs(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        string targetToken = args[0].Text;
        string? subjectToken = args.Count > 1 && !string.IsNullOrWhiteSpace(args[1].Text) ? args[1].Text : null;
        List<(string RuleId, string Verb, string Label)> matches = InteractionEngine.QueryVerbs(campaign.Runner, targetToken, subjectToken);
        List<IReadOnlyList<(string Name, ScriptArg Value)>> rows = [];
        foreach ((string ruleId, string verb, string label) in matches)
        {
            rows.Add(
            [
                ("rule", ScriptArg.Of(ruleId)),
                ("verb", ScriptArg.Of(verb)),
                ("label", ScriptArg.Of(label)),
            ]);
        }

        return ScriptArg.Records(rows);
    }

    private static ScriptArg QueryExplainInteraction(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        string verb = args.Count > 0 ? args[0].Text : "";
        string target = args.Count > 1 ? args[1].Text : "";
        string? subject = args.Count > 2 && !string.IsNullOrWhiteSpace(args[2].Text) ? args[2].Text : null;

        ExplainResult explained = InteractionEngine.ExplainLive(campaign.Runner, verb, subject, target);
        List<IReadOnlyList<(string, ScriptArg)>> outcomeRows = [];
        if (explained.MaterialOutcomes is not null)
        {
            foreach (StimulusEngine.ExplainMaterialOutcome m in explained.MaterialOutcomes)
            {
                outcomeRows.Add([
                    ("stimulus", ScriptArg.Of(m.StimulusId)),
                    ("raw_amount", ScriptArg.Of(m.RawAmount)),
                    ("effective_amount", ScriptArg.Of(m.EffectiveAmount)),
                    ("effects", ScriptArg.Of(string.Join(", ", m.Effects))),
                ]);
            }
        }

        static ScriptArg OptText(string? value) => value is not null ? ScriptArg.Of(value) : ScriptArg.Null;

        return ScriptArg.Record([
            ("selected_place", OptText(explained.SelectedPlace)),
            ("selected_area", OptText(explained.SelectedArea)),
            ("target_kind", OptText(explained.TargetKind)),
            ("winner", OptText(explained.WinnerRuleId)),
            ("exclusion_reason", OptText(explained.ExclusionReason)),
            ("exclusion_detail", OptText(explained.ExclusionDetail)),
            ("distance", ScriptArg.Of(explained.Distance is double d ? (decimal)Math.Round(d, 4) : -1m)),
            ("obstructed", ScriptArg.Of(explained.Obstructed == true)),
            ("transmission", OptText(explained.Transmission)),
            ("material_outcomes", ScriptArg.Records(outcomeRows)),
        ]);
    }

    private static ClockDeadline? NextClockWork(DomainContext context, ClockTimeBasis basis)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignRunner runner = campaign.Runner;
        SystemicRuntimeState runtime = StateOf(runner.State.Domains);
        EnsureClockArea(runner, runtime);
        if (!runtime.ClockIndex.IsBuilt)
        {
            StimulusEngine.RebuildIndex(runner, runtime.ClockIndex);
        }

        long? at = basis == ClockTimeBasis.Calendar ? runtime.ClockIndex.NextCalendarMs : runtime.ClockIndex.NextSimulationMs;
        return at is long due ? new ClockDeadline(basis, due) : null;
    }

    private static void RunClockWork(DomainContext context, ClockTimeBasis basis)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignRunner runner = campaign.Runner;
        SystemicRuntimeState runtime = StateOf(runner.State.Domains);
        EnsureClockArea(runner, runtime);
        long nowMs = StimulusEngine.CurrentGameMs(runner);
        StimulusEngine.AdvanceClock(runner, nowMs, campaign.Dice, runtime.ClockIndex, campaign.FactSink, basis);
    }

    /// <summary>Rebuilds the derived cross-area <see cref="ConditionClockIndex"/> from saved campaign state.</summary>
    public static void RebuildIndex(CampaignRunner runner)
    {
        if (Find(runner.State.Domains) is not SystemicRuntimeState runtime)
        {
            return;
        }

        StimulusEngine.RebuildIndex(runner, runtime.ClockIndex);
    }

    /// <summary>Marks the derived <see cref="ConditionClockIndex"/> dirty when party membership or slot ordering shifts (#12015).</summary>
    internal static void MarkClockIndexDirty(CampaignState state) =>
        Find(state.Domains)?.ClockIndex.MarkDirty();

    /// <summary>Schedules a character's committed timed conditions under its permanent ID.</summary>
    internal static void SyncClockIndex(CampaignState state, Character character)
    {
        if (Find(state.Domains) is not SystemicRuntimeState runtime)
        {
            return;
        }

        if (Claims.Holds(state, character))
        {
            // Timers just set are held from now, which rebuilding the index does.
            runtime.ClockIndex.MarkDirty();
        }
        else if (ReferenceEquals(state.Characters.AllCharacters.Find(character.Id), character))
        {
            runtime.ClockIndex.ScheduleTurns(character.ActiveConditions, state.Time.GameMs, state.IsFighting(character));
            runtime.ClockIndex.Update(EntityPlace.Character(character.Id).Key, character.ActiveConditions);
        }
    }

    /// <summary>Seeds initial authored object conditions in the current area and schedules them.</summary>
    public static void InitializeCurrentArea(CampaignRunner runner)
    {
        if (Find(runner.State.Domains) is not SystemicRuntimeState runtime)
        {
            return;
        }

        StimulusEngine.InitializeAreaConditions(runner, runner.State.Area, runtime.ClockIndex);
        runtime.ClockArea = runner.State.Area.QualifiedId;
    }

    private static void EnsureClockArea(CampaignRunner runner, SystemicRuntimeState runtime)
    {
        if (runtime.ClockArea != runner.State.Area.QualifiedId)
        {
            StimulusEngine.InitializeAreaConditions(runner, runner.State.Area, runtime.ClockIndex);
            runtime.ClockArea = runner.State.Area.QualifiedId;
        }
    }

    /// <summary>Attempts to dispatch any authored verb rule from a full command string (verb + args).</summary>
    public static List<PlayFact>? TryDispatchRaw(CampaignRunner runner, string rawCommand, DiceRoller dice)
    {
        string trimmed = rawCommand.Trim();
        int space = trimmed.IndexOf(' ');
        if (space <= 0 || space >= trimmed.Length - 1)
        {
            return null;
        }

        return TryDispatch(runner, trimmed[..space], trimmed[(space + 1)..], dice);
    }

    /// <summary>Attempts to dispatch any authored verb rule (called from both built-in commands and fallback verb dispatch).</summary>
    public static List<PlayFact>? TryDispatch(CampaignRunner runner, string verb, string rawArgs, DiceRoller dice)
    {
        if (Find(runner.State.Domains) is not SystemicRuntimeState runtime)
        {
            return null;
        }

        StimulusEngine.InitializeAreaConditions(runner, runner.State.Area, runtime.ClockIndex);
        (string? subjectToken, string targetToken) = ParseSubjectAndTarget(StripVerbPreposition(verb, rawArgs));
        if (string.IsNullOrWhiteSpace(targetToken))
        {
            return null;
        }

        List<PlayFact>? result = InteractionEngine.TryExecuteVerb(runner, verb, subjectToken, targetToken, dice, runtime.ClockIndex, runtime.Handlers);
        if (result is not null && !result.Any(f => f is RefusedFact))
        {
            runner.LastFastSystemicMatch = new CampaignRunner.SystemicNoMatchingRule(verb.Trim().ToLowerInvariant(), subjectToken, targetToken);
        }

        return result;
    }

    /// <summary>
    /// Explains why an authored systemic interaction verb refused (e.g. wrong item on a matching target,
    /// missing carried item, unmet target condition, or bare <c>verb item</c> without target) so players
    /// receive an actionable interaction refusal instead of a misleading <c>"not a command"</c> fallback.
    /// </summary>
    public static string? ExplainRefusal(CampaignRunner runner, string verb, string rawArgs) =>
        ExplainRefusal(runner, verb, rawArgs, out _);

    /// <summary>
    /// Explains a systemic refusal and populates <paramref name="noMatchingRule"/> when the command failed
    /// strictly because no authored interaction rule matched existing, reachable entities (<c>no_matching_rule</c>).
    /// </summary>
    public static string? ExplainRefusal(
        CampaignRunner runner,
        string verb,
        string rawArgs,
        out CampaignRunner.SystemicNoMatchingRule? noMatchingRule)
    {
        noMatchingRule = null;
        if (Find(runner.State.Domains) is not SystemicRuntimeState runtime)
        {
            return null;
        }

        StimulusEngine.InitializeAreaConditions(runner, runner.State.Area, runtime.ClockIndex);
        (string? subjectToken, string targetToken) = ParseSubjectAndTarget(StripVerbPreposition(verb, rawArgs));
        if (string.IsNullOrWhiteSpace(targetToken))
        {
            return null;
        }

        string? refusal = InteractionEngine.ExplainRefusal(runner, verb, subjectToken, targetToken, out bool isNoMatchingRule);
        if (refusal is not null && isNoMatchingRule)
        {
            noMatchingRule = new CampaignRunner.SystemicNoMatchingRule(verb.Trim().ToLowerInvariant(), subjectToken, targetToken);
        }

        return refusal;
    }

    /// <summary>
    /// Parses a free-form command (such as <c>dump item_baking_soda on grease_pan</c> or
    /// <c>light water_basin with item_matches</c>) into a candidate Osiris interaction tuple.
    /// </summary>
    public static bool TryParseOsirisCandidate(
        string rawCommand,
        out string verb,
        out string? subjectToken,
        out string targetToken)
    {
        verb = "";
        subjectToken = null;
        targetToken = "";
        string trimmed = rawCommand.Trim();
        int space = trimmed.IndexOf(' ');
        if (space <= 0 || space >= trimmed.Length - 1)
        {
            return false;
        }

        verb = trimmed[..space].Trim().ToLowerInvariant();
        string rawArgs = trimmed[(space + 1)..].Trim();
        (subjectToken, targetToken) = ParseSubjectAndTarget(StripVerbPreposition(verb, rawArgs));
        return !string.IsNullOrWhiteSpace(verb) && !string.IsNullOrWhiteSpace(targetToken);
    }

    private static string StripVerbPreposition(string verb, string rawArgs)
    {
        string trimmed = rawArgs.Trim();
        if (verb.Equals("look", StringComparison.OrdinalIgnoreCase)
            && trimmed.StartsWith("at ", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[3..].TrimStart();
        }

        return trimmed;
    }

    /// <summary>
    /// Dev/debug helper that delivers a declared systemic stimulus directly to an entity or tile (<c>tile:x,y</c>).
    /// Intentionally kept off the normal player command surface (<c>tales play</c> / <c>Commands:</c> help list)
    /// so players and blind playtest agents cannot invoke zero-cost infinite range stimulus delivery.
    /// </summary>
    public static List<PlayFact> DeliverStimulusDebug(CampaignRunner runner, string stimulusToken, decimal amount, string targetToken, ITalesRandom random)
    {
        List<PlayFact> facts = [];
        if (amount <= 0m)
        {
            facts.Add(new RefusedFact("Stimulus amount must be positive."));
            return facts;
        }

        if (runner.Rules.Find(SystemicDefinitions.Stimulus, stimulusToken, out string? problem) is not Definition stim)
        {
            facts.Add(new RefusedFact(problem ?? $"Unknown stimulus '{stimulusToken}'."));
            return facts;
        }

        ResolvedEntity? target = InteractionEngine.ResolveEntityToken(runner, targetToken, preferInventory: false);
        if (target is null)
        {
            facts.Add(new RefusedFact($"Could not find target '{targetToken}'."));
            return facts;
        }

        SystemicRuntimeState runtime = StateOf(runner.State.Domains);
        StimulusEngine.InitializeAreaConditions(runner, runner.State.Area, runtime.ClockIndex);
        long nowMs = StimulusEngine.CurrentGameMs(runner);
        using ITalesRandomStream stream = random.CreateScoped(runner.State.Seed, $"tales.deliver.{runner.State.Commands}");
        DiceRoller dice = new(random, stream);
        StimulusEngine.DeliverStimulus(runner, stim, amount, target.Place, null, nowMs, dice, runtime.ClockIndex, facts);
        runner.PartyStatus.EnsureEmptyPartyWipeFallback(runner.State.Area, dice, facts);
        return facts;
    }

    /// <summary>Parses binary (<c>dough in oven</c>, <c>flint on wood</c>, <c>torch with water</c>) vs unary (<c>oven</c>) arguments.</summary>
    internal static (string? Subject, string Target) ParseSubjectAndTarget(string rawArgs)
    {
        string trimmed = rawArgs.Trim();
        if (trimmed.Length == 0)
        {
            return (null, "");
        }

        foreach (string prep in new[] { " on ", " in ", " into ", " onto ", " with ", " at ", " to " })
        {
            int idx = trimmed.IndexOf(prep, StringComparison.OrdinalIgnoreCase);
            if (idx > 0 && idx + prep.Length < trimmed.Length)
            {
                string left = trimmed[..idx].Trim();
                string right = trimmed[(idx + prep.Length)..].Trim();
                // For "<verb> <target> with <tool>" (e.g. "light oven with flint"), swap so tool is subject and oven is target!
                if (prep.Equals(" with ", StringComparison.OrdinalIgnoreCase))
                {
                    return (right, left);
                }

                return (left, right);
            }
        }

        return (null, trimmed);
    }

    private static JsonObject ProjectSystemic(CampaignRunner runner)
    {
        string areaId = runner.State.Area.QualifiedId;
        string prefix = areaId + "@";

        JsonArray tiles = [];
        foreach ((string key, ConditionSet conds) in runner.State.Features.TileConditions.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (conds.Count == 0 || !key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            string coords = key[prefix.Length..];
            int comma = coords.IndexOf(',');
            if (comma <= 0 || !int.TryParse(coords[..comma], out int x) || !int.TryParse(coords[(comma + 1)..], out int y))
            {
                continue;
            }

            tiles.Add((JsonNode?)new JsonObject
            {
                ["x"] = x,
                ["y"] = y,
                ["conditions"] = ProjectConditionList(conds),
            });
        }

        JsonArray objects = [];
        if (runner.State.Area.Json.TryGetProperty("objects", out JsonElement objDefs) && objDefs.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement objDef in objDefs.EnumerateArray())
            {
                string objId = objDef.GetProperty("id").GetString()!;
                string key = StimulusEngine.ObjectKey(areaId, objId);
                runner.State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? os);
                if (os?.Removed == true || (os is null || (os.ActiveConditions.Count == 0 && os.TransformedTo is null)))
                {
                    continue;
                }

                int ox = os.X ?? objDef.GetProperty("at")[0].GetInt32();
                int oy = os.Y ?? objDef.GetProperty("at")[1].GetInt32();
                objects.Add((JsonNode?)new JsonObject
                {
                    ["id"] = objId,
                    ["x"] = ox,
                    ["y"] = oy,
                    ["lit"] = os.Lit,
                    ["transformed_to"] = os.TransformedTo,
                    ["conditions"] = ProjectConditionList(os.ActiveConditions),
                });
            }
        }

        JsonArray party = [];
        for (int i = 0; i < runner.State.Party.Count; i++)
        {
            Character member = runner.State.Party[i];
            party.Add((JsonNode?)new JsonObject
            {
                ["member"] = i + 1,
                ["name"] = member.Name,
                ["conditions"] = ProjectConditionList(member.ActiveConditions),
            });
        }

        return new JsonObject
        {
            ["area"] = areaId,
            ["tiles"] = tiles,
            ["objects"] = objects,
            ["party"] = party,
        };
    }

    private static JsonArray ProjectConditionList(ConditionSet set)
    {
        JsonArray arr = [];
        foreach (ActiveCondition ac in set.Entries)
        {
            JsonObject vals = [];
            foreach ((string k, decimal v) in ac.Values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                vals[k] = v;
            }

            arr.Add((JsonNode?)new JsonObject
            {
                ["id"] = ac.Condition.QualifiedId,
                ["slot"] = ac.Slot,
                ["values"] = vals,
            });
        }

        return arr;
    }

    private sealed class VerbsQueryCommand : Command<string>
    {
        public override string Verb => "verbs";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["verbs <target>", "verbs <target> with <subject>"];

        public override string Description => "Lists all authored interaction verbs currently applicable to a target entity.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = string.Join(" ", words.Skip(1)).Trim();
            return true;
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (string.IsNullOrWhiteSpace(payload))
            {
                campaign.FactSink.Add(new RefusedFact("Usage: verbs <target> [with <subject>]"));
                return;
            }

            (string? subj, string targ) = ParseSubjectAndTarget(payload);
            List<(string RuleId, string Verb, string Label)> matches = InteractionEngine.QueryVerbs(campaign.Runner, targ, subj);
            if (matches.Count == 0)
            {
                campaign.FactSink.Add(new TextFact($"No authored interactions apply to {targ}."));
                return;
            }

            string summary = string.Join(", ", matches.Select(m => $"{m.Verb} ({m.Label}) [{m.RuleId}]"));
            campaign.FactSink.Add(new TextFact($"Verbs for {targ}: {summary}"));
        }
    }
}
