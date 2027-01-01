using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Grids;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Core.Campaigns;

/// <summary>Compact, pure snapshot of the current command context for optional external input routers.</summary>
public sealed record ParserContextSnapshot(
    string Mode,
    string? Area,
    string? Location,
    IReadOnlyList<string> ValidCommands,
    IReadOnlyList<string> Targets,
    IReadOnlyList<string> Exits);

/// <summary>
/// The campaign command surface: start a campaign, then take commands
/// (move, turn, choose, look, status). Each call returns what happened as
/// facts. The CLI and the Game drive the same commands, passing Engine
/// Random from inside their host callback; ordinary commands roll command n
/// on scope tales.play.n from the campaign's seed. Manual live combat uses
/// its own keyed scope and persists the next draw key, so the owner can be
/// reconstructed on a later callback without retaining an Engine stream.
/// </summary>
/// <exception cref="RuleFailure">A rule expression failed; it names the definition, file and path.</exception>
public sealed partial class CampaignRunner
{
    private static readonly string[] BuiltInCommandSyntax =
    [
        "talk [direction|name]",
        "act <id>",
        "journal [category]",
        "codex [category]",
        "leave",
        "tick [n]",
        "wait <duration>",
        "simulation [retry|set_aside]",
        "simulation bring_back <simulation> <group>",
        "pause",
        "resume",
        "superhot [on|off|toggle]",
        "hold <input>",
        "release [input]",
        "status",
        "help [command|all]",
    ];

    /// <summary>Sorted custom command verbs registered by loaded module scripts (omitting <c>{ hidden: true }</c> commands unless requested).</summary>
    public static IReadOnlyList<string> ScriptCommandVerbs(ScriptSet? scripts, bool includeHidden = false)
    {
        if (scripts is null || scripts.Modules.Count == 0)
        {
            return [];
        }

        return scripts.Modules
            .SelectMany(module => includeHidden
                ? module.Commands
                : module.Commands.Where(verb => !module.HiddenCommands.Contains(verb)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(verb => verb, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The commands play understands for <paramref name="domains"/> (and optional module <paramref name="scripts"/>), for help text and errors.</summary>
    public static string CommandListFor(DomainRegistry domains, ScriptSet? scripts = null)
    {
        List<string> entries = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (ICommand command in domains.Commands)
        {
            foreach (string syntax in command.Syntax)
            {
                if (seen.Add(syntax))
                {
                    entries.Add(syntax);
                }
            }
        }

        foreach (string syntax in BuiltInCommandSyntax)
        {
            if (seen.Add(syntax))
            {
                entries.Add(syntax);
            }
        }

        foreach (string verb in ScriptCommandVerbs(scripts))
        {
            if (seen.Add(verb))
            {
                entries.Add(verb);
            }
        }

        return string.Join(", ", entries);
    }

    /// <summary>The commands play understands under the default domain set, for help text and errors.</summary>
    public static string CommandList => CommandListFor(TalesDomains.Default);

    /// <summary>
    /// The verbs of the game's own commands for <paramref name="domains"/> (its registered
    /// domain commands plus the built-in runner commands), which panels may send and a module's
    /// script command may not take.
    /// </summary>
    public static IReadOnlySet<string> HostVerbsFor(DomainRegistry domains)
    {
        HashSet<string> verbs = new(StringComparer.Ordinal);
        foreach (ICommand command in domains.Commands)
        {
            verbs.Add(command.Verb);
        }

        foreach (string syntax in BuiltInCommandSyntax)
        {
            verbs.Add(syntax.Split(' ')[0]);
        }

        if (GridWorldDomain.IsIn(domains))
        {
            verbs.Add("move");
        }

        return verbs;
    }

    /// <summary>The verbs of the game's own commands under the default domain set.</summary>
    public static IReadOnlySet<string> HostVerbs => HostVerbsFor(TalesDomains.Default);

    private readonly CampaignState _state;
    private RuleSet _rules;
    private ISpatialWorld? _world;
    private ContinuousWorld? _continuous;

    private ISpatialBackend? _spatialBackend;

    /// <summary>Optional Engine-backed spatial collision host for continuous 3D areas.</summary>
    public ISpatialBackend? SpatialBackend
    {
        get => _spatialBackend;
        set
        {
            _spatialBackend = value;
            ContinuousWorldDomain.RefreshInitialGrounded(this);
        }
    }

    /// <summary>The smoke and water of the area on screen, while a host runs them (<see cref="Domains.Flows.FlowsDomain"/>).</summary>
    public IAreaFlows? Flows { get; set; }

    /// <summary>
    /// Optional persistence store for the opt-in cross-module character stable
    /// (<c>stable_characters</c>, <c>export_to_stable</c>, <c>import_from_stable</c>, <c>remove_from_stable</c>).
    /// Wired by the Game and CLI hosts; null when no cross-module stable is attached.
    /// </summary>
    public Kernel.Persistence.IStateStore? StableStore { get; set; }

    /// <summary>
    /// The default controller for party combatants created by this runner.
    /// Automatic preserves the CLI's historical all-AI behaviour; Game sets
    /// this to Manual before entering a campaign for player-controlled fights.
    /// </summary>
    public CombatControlMode DefaultCombatControl { get; set; } = CombatControlMode.Automatic;

    /// <summary>Retains actual authored behavior proposals for CLI or test traces.</summary>
    public bool CollectCombatBehaviorTraces { get; set; }

    /// <param name="rules">The module set's rules; the runner adds the areas <paramref name="state"/> generated.</param>
    public CampaignRunner(RuleSet rules, CampaignState state)
    {
        _rules = rules.ModuleRules.With(Generation.GeneratedAreas.DefinitionsOf(state.Generated));
        _state = state;
        _clockArea = state.Area;
        _areaSuperhot = EvaluateClock(state.Area).IsSuperhot;
        int stepMs = StepMsOf(state.Campaign);
        if (state.Clock.StepMs != stepMs)
        {
            // A new game's clock takes the campaign's step; a save's was read with it.
            state.Clock = new KernelClock(stepMs);
        }

        Claims.Settle();
        Domains.Systemic.SystemicDomain.RebuildIndex(this);
        foreach (Simulation simulation in _rules.Domains.Simulations)
        {
            simulation.Open?.Invoke(new CampaignContext(this, null, []));
        }

        ItemMoves.Begin();
        ContinuousWorldDomain.RefreshInitialGrounded(this);
    }

    public CampaignState State => _state;

    /// <summary>
    /// The campaign's rules: the module set's, plus the areas it has generated.
    /// They change when play makes a new area, so read them from here rather
    /// than keeping the module set's.
    /// </summary>
    public RuleSet Rules => _rules;

    /// <summary>Who has which item, and what tells modules when that changes.</summary>
    internal ItemMoves ItemMoves => _itemMoves ??= new ItemMoves(this);

    private ItemMoves? _itemMoves;

    /// <summary>How this campaign's party carries what it isn't wearing (reflects any runtime <c>set_pack_capacity</c> override).</summary>
    public PackRules Packs => PackRules.Of(_state.Campaign, _state.Domains);

    /// <summary>Optional runtime override for verbose interaction/journal refusal diagnostics (null uses <c>campaign.journal.verbose</c>, default false).</summary>
    public bool? VerboseFeedbackOverride { get; set; }

    /// <summary>
    /// Test-harness / scripted-play mode: when true, text events with <c>page_wait: true</c> pause the event chain
    /// until a <c>continue</c> command resumes it so each page emits its own step/checkpoint (#12202).
    /// False in normal production play.
    /// </summary>
    public bool PauseOnPageWait { get; set; }

    /// <summary>Whether the runner is currently paused at a <c>page_wait</c> boundary waiting for <c>continue</c>.</summary>
    public bool AwaitingPageWait => _awaitingPageWait;

    /// <summary>Marks a <c>page_wait</c> pause when <see cref="PauseOnPageWait"/> is enabled (for <c>emit_text</c> script ops).</summary>
    internal void MarkPageWait()
    {
        if (PauseOnPageWait)
        {
            _awaitingPageWait = true;
        }
    }

    /// <summary>Queues deferred script work to resume in order once <c>continue</c> clears the current <c>page_wait</c> pause (#12202).</summary>
    internal void DeferAfterPageWait(Action<DomainContext> continuation)
    {
        if (_resumedPageWaitContinuations is not null)
        {
            _resumedPageWaitContinuations.Add(continuation);
        }
        else
        {
            _pendingPageWaitContinuations.AddLast(continuation);
        }
    }

    private bool _awaitingPageWait;
    private List<Action<DomainContext>>? _resumedPageWaitContinuations;
    private Definition? _pendingPageWaitNext;
    private readonly LinkedList<Action<DomainContext>> _pendingPageWaitContinuations = [];

    /// <summary>Whether empty-space interactive commands emit verbose diagnostic refusals (for CLI/agent playtesters or <c>journal.verbose: true</c>).</summary>
    public bool VerboseFeedback => VerboseFeedbackOverride
        ?? (_state.Campaign.Json.TryGetProperty("journal", out JsonElement journalEl)
            && journalEl.ValueKind == JsonValueKind.Object
            && journalEl.TryGetProperty("verbose", out JsonElement verboseEl)
            && verboseEl.ValueKind == JsonValueKind.True);

    /// <summary>Clones the campaign's authored <c>starting_party</c>, or its one <c>player</c>, into a fresh party, or null when the campaign uses party creation.</summary>
    public static List<Character>? StartingParty(RuleSet rules, Definition campaign)
    {
        if (PartyDomain.PlaysAlone(campaign))
        {
            return [rules.Prototypes[rules.Reference(campaign, "$.player")].Copy()];
        }

        if (!campaign.Json.TryGetProperty("starting_party", out JsonElement entries))
        {
            return null;
        }

        List<Character> party = [];
        for (int index = 0; index < entries.GetArrayLength(); index++)
        {
            party.Add(rules.Prototypes[rules.Reference(campaign, $"$.starting_party[{index}]")].Copy());
        }

        return party;
    }

    /// <summary>
    /// A new campaign: the party at the start entry, variables at their initial values. The
    /// characters given are reusable input, so the campaign plays copies of them.
    /// </summary>
    public static CampaignState NewState(RuleSet rules, Definition campaign, IEnumerable<Character> party, ulong seed, IEnumerable<Character>? roster = null)
    {
        Definition area = rules.Reference(campaign, "$.start.area");
        CampaignState state = new() { Campaign = campaign, Seed = seed, Domains = DomainState.New(rules.Domains), Area = area };
        if (!PartyDomain.IsIn(rules.Domains) && party.Any())
        {
            throw new RuleFailure(new ModuleDiagnostic(
                "play.party",
                $"{campaign.Name}'s module set has no party domain, so it starts with no party characters.",
                campaign.Module,
                campaign.File,
                "$.party"));
        }

        Character AddStartingCharacter(Character template, bool waiting)
        {
            Character character = template.Copy();

            // Perception and identity belong to this campaign, never to one the character was in before.
            character.Perception = null;
            if (!state.Characters.AllCharacters.AddNew(character, out string problem))
            {
                throw new RuleFailure(new ModuleDiagnostic(
                    "play.character-id",
                    $"{character.Name} can't start this campaign. {problem}",
                    campaign.Module, campaign.File));
            }

            CharacterMaker.Finish(rules, character, state);
            if (waiting)
            {
                state.Characters.Wait(character, Waiting.Tavern);
            }
            else
            {
                state.Party.Add(character);
            }

            return character;
        }

        if (PartyDomain.PlaysAlone(campaign))
        {
            state.Characters.PlayAlone();
        }
        else if (campaign.Json.TryGetProperty("party", out JsonElement sized) && sized.TryGetProperty("fallen", out JsonElement fallen))
        {
            state.Characters.PlayerParty!.LeavesFallen = fallen.GetString() == PartyFields.Left;
        }

        foreach (Character member in party)
        {
            AddStartingCharacter(member, waiting: false);
        }

        Domains.Tactics.PartyFormation.Settle(rules, state);
        foreach (Character character in state.Party)
        {
            // A new adventure: only a character already calling on a former class forfeits its experience.
            character.ForfeitsExperience = character.UsesFormerClasses;
        }

        if (roster is not null)
        {
            if (!PartyDomain.IsIn(rules.Domains) && roster.Any())
            {
                throw new RuleFailure(new ModuleDiagnostic(
                    "play.party",
                    $"{campaign.Name}'s module set has no party domain, so it takes no reserve roster.",
                    campaign.Module,
                    campaign.File,
                    "$.party"));
            }

            foreach (Character reserve in roster)
            {
                AddStartingCharacter(reserve, waiting: true).ForfeitsExperience = reserve.UsesFormerClasses;
            }
        }

        if (campaign.Json.TryGetProperty("starting_roster", out JsonElement startingRoster))
        {
            HashSet<Definition> present = state.Party.Concat(state.Roster).Where(c => c.Template is not null).Select(c => c.Template!).ToHashSet();
            for (int index = 0; index < startingRoster.GetArrayLength(); index++)
            {
                Definition definition = rules.Reference(campaign, $"$.starting_roster[{index}]");
                if (present.Contains(definition))
                {
                    continue;
                }

                AddStartingCharacter(rules.Prototypes[definition], waiting: true);
            }
        }

        Placing.Settle(rules, state);
        PackRules.Of(campaign, state.Domains).Settle(state);

        Evaluator evaluator = new(rules, null);
        foreach (Definition variable in rules.Variables.Values)
        {
            state.Variables[variable.Id] = variable.Json.TryGetProperty("pick", out _)
                ? VariablesDomain.Picked(rules, variable, seed, evaluator)
                : Located(variable, "$.initial", () => evaluator.Evaluate(rules.Expression(variable, "$.initial"), null, null));
        }

        // Apply any carried pre-game legacy import story_flags that match declared campaign variables (R12007-3).
        foreach (Character member in state.Party.Concat(state.Roster))
        {
            foreach ((string flagKey, Value flagVal) in member.StoryFlags)
            {
                if (TryResolveStoryFlag(rules, flagKey, flagVal, out string? variableId, out _))
                {
                    state.Variables[variableId!] = flagVal;
                }
            }
        }

        foreach (Definition knownArea in rules.OfType(DefinitionTypes.Area))
        {
            Dictionary<string, Value> values = state.ValuesFor(knownArea);
            foreach (Definition variable in rules.AreaVariables.Values)
            {
                values[variable.Id] = Located(variable, "$.initial", () => evaluator.Evaluate(rules.Expression(variable, "$.initial"), null, null));
            }
        }

        JsonElement entry = area.Json.GetProperty("entries").GetProperty(campaign.Json.GetProperty("start").GetProperty("entry").GetString()!);
        GridExploration.PlaceAt(state, area, entry);
        Puzzles.SeedFloorItems(rules, state);
        return state;
    }

    /// <summary>
    /// Resolves and type-checks a story flag against declared campaign variables (R12007-3),
    /// accepting either a local variable ID or qualified <c>module:id</c>.
    /// </summary>
    public static bool TryResolveStoryFlag(RuleSet rules, string rawKey, Value value, out string? variableId, out string? error)
    {
        variableId = null;
        error = null;
        string trimmed = rawKey.Trim();
        Definition? variable = rules.Variables.GetValueOrDefault(trimmed)
            ?? rules.Find(DefinitionTypes.Variable, trimmed, out _);
        if (variable is null)
        {
            error = $"Unknown campaign variable '{rawKey}' in story_flags.";
            return false;
        }

        string expectedName = variable.Json.GetProperty("value_type").GetString()!;
        ExprType expected = expectedName switch
        {
            "boolean" => ExprType.Boolean,
            "number" => ExprType.Number,
            "text" => ExprType.Text,
            _ => ExprType.Text,
        };
        if (value.Type != expected)
        {
            error = $"Story flag '{rawKey}' has type {value.Type.ToString().ToLowerInvariant()}, but variable '{variable.QualifiedId}' expects {expectedName}.";
            return false;
        }

        variableId = variable.Id;
        return true;
    }

    /// <summary>Begins play: where the party is, then the campaign's intro event. Rolls on scope tales.play.0.</summary>
    public List<PlayFact> Begin(ITalesRandom random)
    {
        ContinuousWorldDomain.RefreshInitialGrounded(this);
        List<PlayFact> facts = [];
        Answering(random, facts, () => facts.AddRange(WithDice(random, Begin)));
        return facts;
    }

    /// <summary>
    /// Takes the next command, rolling on its own scope. Time still passing after a pause for too much work
    /// passes first, and what asked for the player is answered last.
    /// </summary>
    public List<PlayFact> Execute(string command, ITalesRandom random)
    {
        LastCommandMissedParser = false;
        LastSystemicNoMatchingRule = null;
        LastFastSystemicMatch = null;
        List<PlayFact> facts = [];
        FinishPassing(random, facts);
        BeginWork();
        Answering(random, facts, () => facts.AddRange(Take(command, random)));
        return facts;
    }

    private List<PlayFact> Take(string command, ITalesRandom random)
    {
        if (!_state.Ended && SimulationCommand(command, random) is List<PlayFact> simulationFacts)
        {
            return simulationFacts;
        }

        if (TimeStopped)
        {
            return WhileTimeStopped(command, random);
        }

        // The clock's own commands pass time or change what's held; they aren't
        // game commands, so they leave the command count (and its dice) alone,
        // as the Game's clock does when it advances time on its own.
        if (!_state.Ended && _state.PendingCombat is null && ClockCommand(command, random) is List<PlayFact> clockFacts)
        {
            return clockFacts;
        }

        // Pure read-only TS project() view inspection (`view` / `view <name>` / `view <mod>:<name>`):
        // spends zero game time, zero dice draws, and leaves command count untouched.
        if (TryRunScriptViewCommand(command) is List<PlayFact> viewFacts)
        {
            return viewFacts;
        }

        // Zero-cost script UI/inspection commands (`command(verb, handler, { costs_time: false })`):
        // spend zero exploration turns, zero dice draws, and leave command count untouched.
        if (TryRunZeroCostScriptCommand(command) is List<PlayFact> zeroCostFacts)
        {
            return zeroCostFacts;
        }

        // A live combat owns its own keyed cursor. Legacy text commands are
        // only inspection/refusal while it waits, so they must not move the
        // campaign command scope used after combat completes.
        if (_state.Ended || _state.PendingCombat is not null)
        {
            return WithDice(random, dice => Execute(command, dice));
        }

        _state.Commands++;
        bool costsTime = false;
        CommandRest? rest = null;
        List<PlayFact> facts = [];
        List<OwedTime> begun = Collect(() => facts = WithDice(random, dice => Execute(command, dice, out costsTime, out rest)));
        rest ??= new CommandRest(command, explored: false, costsTime) { Refused = facts.Any(fact => fact is RefusedFact), Passed = true };
        if (begun.Count > 0)
        {
            RunBegun(begun, random, facts);
            FinishCommand(rest, random, facts);
        }
        else
        {
            PassActionTime(rest, random, facts);
        }

        return facts;
    }

    /// <summary>Whether <paramref name="command"/> still runs after a failed wake: it only looks, or it deals with the failure.</summary>
    public static bool RunsWhileTimeStopped(string command)
    {
        string[] words = SplitWords(command);
        return words.Length > 0
            && (words[0].ToLowerInvariant() is "simulation" or "status" or "journal" or "codex" or "inspect" or "help" or "view"
                || (words.Length == 1 && words[0].ToLowerInvariant() is "look" or "pause" or "resume"));
    }

    /// <summary>
    /// Takes a command after a failed wake: the game can be looked at, without a script, a queued event or
    /// the command count (and its dice) taking part, so that a retry finds everything as the wake left it.
    /// </summary>
    private List<PlayFact> WhileTimeStopped(string command, ITalesRandom random)
    {
        string[] words = SplitWords(command);
        string verb = words.Length == 0 ? "" : words[0].ToLowerInvariant();
        if (verb is "pause" or "resume" && words.Length == 1)
        {
            return ClockCommand(command, random)!;
        }

        if (TryRunScriptViewCommand(command) is List<PlayFact> viewFacts)
        {
            return viewFacts;
        }

        return RunsWhileTimeStopped(command)
            ? WithDice(random, dice => Execute(command, dice))
            : [new RefusedFact(StoppedRefusal())];
    }

    /// <summary>
    /// Structured record of a systemic verb command that parsed cleanly onto existing, reachable entities
    /// (used for <see cref="LastSystemicNoMatchingRule"/> escalation to Osiris and fast-rule audit logging).
    /// </summary>
    public sealed record SystemicNoMatchingRule(string Verb, string? SubjectToken, string TargetToken);

    /// <summary>
    /// True when the most recent top-level <see cref="Execute(string, ITalesRandom)"/> fell through
    /// to an unknown command or invalid command syntax refusal (as opposed to an in-game refusal).
    /// </summary>
    public bool LastCommandMissedParser { get; private set; }

    /// <summary>
    /// Populated when the most recent top-level <see cref="Execute(string, ITalesRandom)"/> refused a
    /// registered systemic verb solely because no authored interaction rule matched existing, reachable
    /// entities (<c>no_matching_rule</c>; never set for reach, obstruction, facing, or missing-entity refusals).
    /// </summary>
    public SystemicNoMatchingRule? LastSystemicNoMatchingRule { get; internal set; }

    /// <summary>
    /// Populated when the most recent top-level <see cref="Execute(string, ITalesRandom)"/> matched and
    /// executed a deterministic authored systemic rule (for optional fast-rule audit telemetry).
    /// </summary>
    public SystemicNoMatchingRule? LastFastSystemicMatch { get; internal set; }

    /// <summary>Captures a compact, pure snapshot of the current command context for optional input routers.</summary>
    public ParserContextSnapshot CaptureParserContext()
    {
        string mode = _state.PendingCombat is not null
            ? "combat"
            : (_state.PendingMenu is not null || _state.PendingCheck is not null || _state.PendingPay is not null)
                ? "choice"
                : EvaluateClock(_state.Area).RunsClock
                    ? "tactics"
                    : "exploration";

        List<string> commands = [.. ContextualCommandList()];
        foreach (string verb in ScriptCommandVerbs(_rules.Scripts))
        {
            if (!commands.Contains(verb, StringComparer.Ordinal))
            {
                commands.Add(verb);
            }
        }

        foreach (ScriptCommandFormInfo form in ActiveCommandForms(all: false))
        {
            if (!commands.Contains(form.Syntax, StringComparer.Ordinal))
            {
                commands.Add(form.Syntax);
            }
        }

        List<string> targets = [];

        // Include nearby spatial targets (2D area.objects, 3D continuous area.interactables, actors, tactical bodies)
        // sorted by distance so Sir sees real scene objects & interactables with both display name and ID (#13107).
        CampaignContext targetCtx = new(this, null, []);
        double playerX = ContinuousWorldDomain.Find(_state.Domains) is ContinuousPoseState cPose ? cPose.X : _state.X + 0.5;
        double playerY = ContinuousWorldDomain.Find(_state.Domains) is ContinuousPoseState cPoseY ? cPoseY.Y : _state.Y + 0.5;
        List<(double Dist, string Label)> spatialTargets = [];
        foreach (WorldTarget wt in _rules.Domains.EnumerateSpatialTargets(targetCtx, _state.Area.QualifiedId))
        {
            if (wt.Concealed || string.Equals(wt.Kind, "item", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            double dist = wt.Position is WorldPoint wp
                ? Math.Sqrt(((wp.X - playerX) * (wp.X - playerX)) + ((wp.Y - playerY) * (wp.Y - playerY)))
                : 999.0;
            string label = !string.IsNullOrWhiteSpace(wt.LocalId) && !string.Equals(wt.LocalId, wt.Name, StringComparison.OrdinalIgnoreCase)
                ? $"{wt.Name} ({wt.LocalId})"
                : wt.Name;
            if (!string.IsNullOrWhiteSpace(label))
            {
                spatialTargets.Add((dist, label));
            }
        }

        foreach ((_, string label) in spatialTargets.OrderBy(t => t.Dist))
        {
            targets.Add(label);
        }

        // Include carried pack and equipped items (party members + shared pack) so Sir recognizes inventory tools (#13107).
        static string FormatItemTarget(ItemCopy copy) =>
            !string.Equals(copy.Item.Id, copy.DisplayName, StringComparison.OrdinalIgnoreCase)
                ? $"{copy.DisplayName} ({copy.Item.Id})"
                : copy.DisplayName;

        foreach (Character member in _state.Party)
        {
            foreach (ItemCopy copy in member.Pack.Copies)
            {
                targets.Add(FormatItemTarget(copy));
            }

            foreach (ItemCopy copy in member.Equipment.Copies)
            {
                targets.Add(FormatItemTarget(copy));
            }
        }

        foreach (ItemCopy copy in _state.Inventory.Copies)
        {
            targets.Add(FormatItemTarget(copy));
        }

        foreach (Character member in _state.Party)
        {
            targets.Add(member.Name);
        }

        foreach (Domains.ActiveActor actor in Actors.InArea(_state.Area))
        {
            if (!string.IsNullOrWhiteSpace(actor.Name))
            {
                targets.Add(actor.Name);
            }
        }

        foreach (FloorItem item in _state.FloorItems)
        {
            if (item.Area == _state.Area
                && Math.Abs(item.X - _state.X) + Math.Abs(item.Y - _state.Y) <= 1)
            {
                targets.Add(FormatItemTarget(item.Copy));
            }
        }

        List<string> exits = [];
        if (GridWorldDomain.IsIn(_rules.Domains))
        {
            AreaMap map = Grid.Map(_state.Area);
            foreach (Facing dir in new[] { Facing.North, Facing.East, Facing.South, Facing.West })
            {
                Edge edge = AreaMap.EffectiveEdge(Grid.EdgeFor(_state.Area, map, _state.X, _state.Y, dir), dir);
                if (edge != Edge.Wall)
                {
                    exits.Add(dir.ToString().ToLowerInvariant());
                }
            }
        }

        return new ParserContextSnapshot(
            Mode: mode,
            Area: _state.Area.Name,
            Location: $"({_state.X},{_state.Y}) facing {_state.Facing.ToString().ToLowerInvariant()}",
            ValidCommands: commands,
            Targets: targets.Distinct(StringComparer.OrdinalIgnoreCase).Take(40).ToList(),
            Exits: exits);
    }

    private int _nestedCommandDepth;
    private int _boardSlideDepth;
    private int _areaEnteredDepth;
    private bool _inTurnHook;
    private bool _pendingExplorationTurnUpkeep;
    private bool _flushedTurnUpkeepThisCommand;

    /// <summary>
    /// Flushes the spent exploration action's per-turn upkeep once before a fight snapshots
    /// <see cref="CampaignState.Party"/> (R12005-13), so live combatants, saved continuations,
    /// and post-fight sync all see the exact upkeep result without double-applying it.
    /// </summary>
    internal bool TryFlushExplorationTurnUpkeepBeforeFight(DiceRoller dice, List<PlayFact> facts)
    {
        if (_nestedCommandDepth != 0
            || !_pendingExplorationTurnUpkeep
            || _flushedTurnUpkeepThisCommand
            || _state.Ended
            || _state.PendingCombat is not null
            || facts.Any(fact => fact is RefusedFact))
        {
            return false;
        }

        _pendingExplorationTurnUpkeep = false;
        _flushedTurnUpkeepThisCommand = true;
        Upkeep.AdvanceTurn(dice, facts);
        PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
        return true;
    }

    private bool CommandLikelyConsumesTurn(string[] words, string verb, DomainContext context)
    {
        if (words.Length == 0)
        {
            return false;
        }

        foreach (ICommand cmd in _rules.Domains.Commands)
        {
            if (cmd.Verb == verb && cmd.Matches(words, context))
            {
                return cmd.CostsTime(words);
            }
        }

        return verb is not ("look" or "status" or "help" or "journal" or "codex" or "tick" or "leave" or "view");
    }

    /// <summary>The area cell currently triggering a cell event, or -1 when outside one; published to campaign.event handlers.</summary>
    internal int TriggerCellX { get; set; } = -1;

    /// <summary>The area cell currently triggering a cell event, or -1 when outside one; published to campaign.event handlers.</summary>
    internal int TriggerCellY { get; set; } = -1;

    /// <summary>Raw unparsed command text currently executing, preserved for typed dialogue input hooks (R12008-1).</summary>
    internal string? CurrentRawCommand { get; private set; }

    /// <summary>Whether the active area (or campaign default) opts into per-action exploration turns (where the people on the map take a turn on every world-mutating action rather than only on movement steps).</summary>
    internal bool IsPerActionTurnMode()
    {
        if (_state.Area.Json.TryGetProperty("turn_mode", out JsonElement areaMode) && areaMode.ValueKind == JsonValueKind.String)
        {
            return string.Equals(areaMode.GetString(), "per_action", StringComparison.OrdinalIgnoreCase);
        }

        if (_state.Campaign.Json.TryGetProperty("turn_mode", out JsonElement campMode) && campMode.ValueKind == JsonValueKind.String)
        {
            return string.Equals(campMode.GetString(), "per_action", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    internal static string ClassifyActionKind(string verb) => verb.ToLowerInvariant() switch
    {
        "north" or "south" or "east" or "west" or "forward" or "back" or "left" or "right" or "around" or "move" or "go" or "step" => "move",
        "pass" or "wait" => "pass",
        "use" or "drink" or "eat" or "read" => "use",
        "cast" => "cast",
        "talk" or "ask" => "talk",
        "take" or "get" or "pickup" or "pick" or "grab" => "pickup",
        "drop" => "drop",
        "throw" or "fling" => "throw",
        "equip" or "unequip" or "wear" or "wield" => "equip",
        "act" => "act",
        "interact" or "open" or "close" or "unlock" or "lock" or "pull" or "push" or "press" or "climb" or "search" or "give" => "interact",
        _ => "command",
    };

    /// <summary>
    /// Advances the persisted exploration turn counter, ticks per-turn condition/item upkeep,
    /// steps area actors in <c>per_action</c> mode, and raises <see cref="RpgHooks.TurnAfter"/> once.
    /// Guarded against re-entrancy when invoked from inside a <c>turn.after</c> handler.
    /// </summary>
    internal void AdvanceExplorationTurn(string verb, string? explicitAction, int cost, DiceRoller dice, List<PlayFact> facts, bool allowDuringPendingCombat = false)
    {
        if (_inTurnHook || cost < 1 || _state.Ended || (!allowDuringPendingCombat && _state.PendingCombat is not null))
        {
            return;
        }

        _inTurnHook = true;
        try
        {
            string action = string.IsNullOrWhiteSpace(explicitAction) ? ClassifyActionKind(verb) : explicitAction;
            for (int i = 0; i < cost; i++)
            {
                _state.ElapsedTurns++;
                if (_flushedTurnUpkeepThisCommand)
                {
                    _flushedTurnUpkeepThisCommand = false;
                    _pendingExplorationTurnUpkeep = false;
                }
                else
                {
                    _pendingExplorationTurnUpkeep = false;
                    Upkeep.AdvanceTurn(dice, facts);
                }

                if ((IsPerActionTurnMode() || string.Equals(verb, "pass", StringComparison.OrdinalIgnoreCase))
                    && !_state.Ended
                    && !IsAwaitingInput()
                    && !EvaluateClock(_state.Area).RunsClock)
                {
                    Actors.Step(dice, facts);
                }

                if (_state.Ended || (!allowDuringPendingCombat && _state.PendingCombat is not null))
                {
                    break;
                }
            }

            Context(dice, facts).Raise(RpgHooks.TurnAfter, new TurnAfterRaised(
                _state.ElapsedTurns,
                action,
                verb,
                cost,
                _state.Area.QualifiedId,
                _state.ElapsedSteps));
            PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
            if (!_state.Ended && _state.PendingCombat is null && !IsAwaitingInput() && Chain.HasContinuations)
            {
                Chain.RunQueued(dice, facts);
                PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
            }
        }
        finally
        {
            _inTurnHook = false;
        }
    }

    private bool _inPassHook;

    /// <summary>
    /// Increments the persisted exploration pass counter and raises <see cref="RpgHooks.ExplorationPass"/>
    /// once per top-level exploration command pass (including look, blocked moves, refusals, no-ops,
    /// and submenu returns), distinct from <see cref="RpgHooks.TurnAfter"/>.
    /// </summary>
    private void RaiseExplorationPass(string rawCommand, string verb, bool consumedTurn, bool refused, DiceRoller dice, List<PlayFact> facts)
    {
        if (_inPassHook
            || _state.Ended
            || !_rules.Domains.HasEventListeners(RpgHooks.ExplorationPass, _rules.Scripts))
        {
            return;
        }

        _inPassHook = true;
        try
        {
            _state.ElapsedPasses++;
            Context(dice, facts).Raise(RpgHooks.ExplorationPass, new ExplorationPassRaised(
                _state.ElapsedPasses,
                rawCommand,
                verb,
                ClassifyActionKind(verb),
                consumedTurn,
                refused,
                _state.Area.QualifiedId,
                _state.X,
                _state.Y,
                _state.ElapsedTurns,
                _state.ElapsedSteps));
            PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
            if (!_state.Ended && _state.PendingCombat is null && !IsAwaitingInput() && Chain.HasContinuations)
            {
                Chain.RunQueued(dice, facts);
                PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
            }
        }
        finally
        {
            _inPassHook = false;
        }
    }

    /// <summary>Raises <see cref="RpgHooks.CharacterTurn"/> for someone whose turn it is.</summary>
    internal void RaiseCharacterTurn(Domains.ActiveActor actor, DiceRoller dice, List<PlayFact> facts)
    {
        int distance = Math.Abs(actor.X - _state.X) + Math.Abs(actor.Y - _state.Y);
        Context(dice, facts).Raise(RpgHooks.CharacterTurn, new CharacterTurnRaised(
            actor.Id,
            actor.Name,
            _state.Area.QualifiedId,
            actor.X,
            actor.Y,
            actor.BehaviorState,
            actor.Movement,
            _state.ElapsedTurns,
            _state.X,
            _state.Y,
            distance));
    }

    /// <summary>Raises <see cref="RpgHooks.BoardObjectSlid"/> after <see cref="Domains.BoardObjects.Slide"/> finishes.</summary>
    internal void RaiseBoardObjectSlid(
        Definition area,
        string kind,
        Facing direction,
        Domains.ObjectSlideResult result,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (_boardSlideDepth >= 16)
        {
            return;
        }

        _boardSlideDepth++;
        try
        {
            Context(dice, facts).Raise(RpgHooks.BoardObjectSlid, new BoardObjectSlidRaised(
                area.QualifiedId,
                result.Id,
                kind,
                Facings.Name(direction),
                result.FromX,
                result.FromY,
                result.ToX,
                result.ToY,
                result.Distance,
                result.StoppedBy,
                result.BlockerId));
        }
        finally
        {
            _boardSlideDepth--;
        }
    }

    /// <summary>Raises <see cref="RpgHooks.AreaEntered"/> when the party enters an area on start or transition.</summary>
    internal void RaiseAreaEntered(string fromAreaId, string entry, DiceRoller dice, List<PlayFact> facts)
    {
        if (_areaEnteredDepth >= 8)
        {
            return;
        }

        _areaEnteredDepth++;
        try
        {
            Context(dice, facts).Raise(RpgHooks.AreaEntered, new AreaEnteredRaised(
                _state.Area.QualifiedId,
                fromAreaId,
                entry,
                _state.X,
                _state.Y));
        }
        finally
        {
            _areaEnteredDepth--;
        }
    }

    /// <summary>Raises <see cref="RpgHooks.DialogueTopicAsked"/> after a matched keyword/topic dialogue reply.</summary>
    internal void RaiseDialogueTopicAsked(
        string speaker,
        string topic,
        string query,
        string table,
        int attitude,
        bool firstTime,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Context(dice, facts).Raise(RpgHooks.DialogueTopicAsked, new DialogueTopicAskedRaised(
            speaker,
            topic,
            query,
            table,
            _state.Area.QualifiedId,
            attitude,
            firstTime));
    }

    /// <summary>Raises <see cref="RpgHooks.VoxelSupportLost"/> when runtime wall removal removes support behind a wall-mounted entity.</summary>
    internal void RaiseVoxelSupportLost(
        string id,
        string kind,
        Definition area,
        double x,
        double y,
        double z,
        int wallX,
        int wallY,
        string face,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (!Rules.Domains.EventPoints.Contains(RpgHooks.VoxelSupportLost))
        {
            return;
        }

        Context(dice, facts).Raise(RpgHooks.VoxelSupportLost, new VoxelSupportLostRaised(
            id,
            kind,
            area.QualifiedId,
            x,
            y,
            z,
            wallX,
            wallY,
            face));
    }

    /// <summary>Asks <see cref="RpgHooks.RecipesList"/> when <c>recipes</c> finds no static crafting definitions.</summary>
    internal RecipesListAnswer? AskRecipesList(DiceRoller dice, List<PlayFact> facts)
    {
        Context(dice, facts).TryAsk(RpgHooks.RecipesList, new RecipesListQuery(_state.Area.QualifiedId), out RecipesListAnswer? answer);
        return answer;
    }

    /// <summary>Runs a registered deterministic command invoked from a bounded script (<c>op({ op: "command", line })</c>), guarded against recursive script loops.</summary>
    internal void ExecuteNestedCommand(string line, DiceRoller dice, List<PlayFact> facts)
    {
        if (_nestedCommandDepth >= 8)
        {
            facts.Add(new RefusedFact($"Nested script command depth limit (8) exceeded while running \"{line}\"."));
            return;
        }

        _nestedCommandDepth++;
        try
        {
            List<PlayFact> nested = Execute(line, dice);
            facts.AddRange(nested);
        }
        finally
        {
            _nestedCommandDepth--;
        }
    }

    /// <summary>Runs an authored event chain directly on its own random scope, for dev console testing.</summary>
    public List<PlayFact> RunEvent(Definition evt, ITalesRandom random)
    {
        List<PlayFact> facts = [];
        FinishPassing(random, facts);
        BeginWork();
        _state.Commands++;
        Answering(random, facts, () => facts.AddRange(WithDice(random, dice =>
        {
            List<PlayFact> ran = [];
            Chain.Run(evt, dice, ran);
            Lighting.RecordExploredCells();
            AutomapDomain.SweepExplored(this);
            return ran;
        })));
        return facts;
    }

    /// <summary>
    /// Runs one of the campaign's own steps (beginning, a command, an event) on its dice
    /// scope, then stores the party formation's positions for whoever joined or left in it
    /// (<see cref="Domains.Tactics.PartyFormation.Settle"/>), so no caller sees an unsettled party. What changed
    /// hands in it is told of first.
    /// </summary>
    private List<PlayFact> WithDice(ITalesRandom random, Func<DiceRoller, List<PlayFact>> step)
    {
        using ITalesRandomStream stream = random.CreateScoped(_state.Seed, $"tales.play.{_state.Commands}");
        DiceRoller dice = new(random, stream);
        List<PlayFact> facts = step(dice);
        ItemMoves.Settle(dice, facts);
        Domains.Tactics.PartyFormation.Settle(_rules, _state);
        return facts;
    }

    private List<PlayFact> Begin(DiceRoller dice)
    {
        _clockArea = null;
        Actors.SnapScheduled(_state.Area);
        Domains.Systemic.SystemicDomain.InitializeCurrentArea(this);
        HotbarDomain.SeedStartingHotbar(this);
        Lighting.RecordExploredCells();
        List<PlayFact> facts = [new ArrivedFact(_state.Area.Name, _state.X, _state.Y, _state.Facing)];
        Claims.PlayerArrives("", dice, facts);
        SyncTactics(dice, facts);
        string startEntry = _state.Campaign.Json.TryGetProperty("start", out JsonElement startEl)
            && startEl.TryGetProperty("entry", out JsonElement startEntryEl)
            && startEntryEl.ValueKind == JsonValueKind.String
                ? startEntryEl.GetString()!
                : "";
        RaiseAreaEntered("", startEntry, dice, facts);
        if (_state.Campaign.Json.TryGetProperty("intro", out _))
        {
            Chain.Run(_rules.Reference(_state.Campaign, "$.intro"), dice, facts);
        }

        SyncTactics(dice, facts);
        Puzzles.SyncWeightedTriggers(_state.Area, dice, facts);
        Lighting.RecordExploredCells();
        AutomapDomain.SweepExplored(this);
        WorldInteraction.ScanPassiveSecrets(this, dice, facts);
        return facts;
    }

    /// <summary>
    /// Splits a command line into argument tokens on ASCII whitespace, keeping
    /// double-quoted (<c>"Sir Roland"</c>) and single-quoted (<c>'Iron Shield'</c>)
    /// phrases together as a single word and unescaping <c>\"</c>, <c>\'</c> and <c>\\</c> inside quotes.
    /// </summary>
    public static string[] SplitWords(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return [];
        }

        List<string> words = [];
        System.Text.StringBuilder current = new();
        char quote = '\0';
        bool hasToken = false;

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < command.Length && (command[i + 1] == quote || command[i + 1] == '\\'))
                {
                    current.Append(command[++i]);
                }
                else if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c == '"' || (c == '\'' && !hasToken && command.IndexOf('\'', i + 1) >= 0))
            {
                quote = c;
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    words.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }

                continue;
            }

            current.Append(c);
            hasToken = true;
        }

        if (hasToken)
        {
            words.Add(current.ToString());
        }

        return words.ToArray();
    }

    private List<PlayFact> Execute(string command, DiceRoller dice) => Execute(command, dice, out _, out _);

    /// <summary>One command. Unknown or impossible commands give a refused fact and change nothing.</summary>
    /// <param name="rest">How far it came with what follows its handler; null when it ended with a look or a refusal before that.</param>
    private List<PlayFact> Execute(string command, DiceRoller dice, out bool costsTime, out CommandRest? rest)
    {
        costsTime = false;
        rest = null;
        List<PlayFact> facts = [];
        string[] words = SplitWords(command);
        string verb = words.Length == 0 ? "" : words[0].ToLowerInvariant();
        bool looksOnly = _nestedCommandDepth == 0 && TimeStopped;
        bool startedInExploration = _nestedCommandDepth == 0 && !looksOnly && !_state.Ended && _state.PendingCombat is null && !IsAwaitingInput();
        if (_state.Ended)
        {
            if (verb == "journal")
            {
                if (words.Length == 1)
                {
                    ShowJournal(facts);
                }
                else
                {
                    ShowCodex(string.Join(" ", words[1..]), facts);
                }

                return facts;
            }

            if (verb == "codex")
            {
                ShowCodex(words.Length > 1 ? string.Join(" ", words[1..]) : null, facts);
                return facts;
            }

            if (verb == "help")
            {
                ShowHelp(words.Length > 1 ? string.Join(" ", words[1..]) : null, facts);
                return facts;
            }

            facts.Add(new RefusedFact("the adventure has ended."));
            return facts;
        }

        bool plainLook = verb == "look" && words.Length == 1;
        if (_state.PendingCombat is not null && !plainLook && verb is not ("status" or "help"))
        {
            if (_rules.Scripts is RustyTales.Sdk.Scripts.ScriptSet combatScripts)
            {
                // Restore the live combat runner before running combat script commands so the first
                // command after loading a saved fight reads/mutates the live combatant state and
                // persists it back into PendingCombat.Continuation (R12003-16).
                if (_state.PendingCombat.Continuation.RandomScope is not null)
                {
                    Fights.ObserveCombat(dice.Random);
                }

                if (combatScripts.TryRunCommand(words, Context(dice, facts), out _))
                {
                    Fights.SyncPendingCombatIfActive();
                    return facts;
                }
            }

            facts.Add(new RefusedFact("combat is waiting for a combat command; inspect the live combat and submit its typed action first."));
            return facts;
        }

        if (_awaitingPageWait)
        {
            if (verb == "continue" && words.Length == 1)
            {
                _awaitingPageWait = false;
                Definition? resumeNext = _pendingPageWaitNext;
                _pendingPageWaitNext = null;
                if (resumeNext is not null)
                {
                    Chain.Run(resumeNext, dice, facts);
                }

                while (!_awaitingPageWait && _pendingPageWaitContinuations.First is LinkedListNode<Action<DomainContext>> nextNode)
                {
                    _pendingPageWaitContinuations.RemoveFirst();
                    List<Action<DomainContext>>? outerResumed = _resumedPageWaitContinuations;
                    List<Action<DomainContext>> staged = [];
                    _resumedPageWaitContinuations = staged;
                    try
                    {
                        nextNode.Value(Context(dice, facts));
                    }
                    finally
                    {
                        _resumedPageWaitContinuations = outerResumed;
                        // Prepend newly-deferred continuations ahead of older pending work while preserving their FIFO order (R12202-3).
                        for (int i = staged.Count - 1; i >= 0; i--)
                        {
                            _pendingPageWaitContinuations.AddFirst(staged[i]);
                        }
                    }
                }

                if (!_awaitingPageWait)
                {
                    Chain.RunQueued(dice, facts);
                }

                return facts;
            }

            if (!plainLook && verb is not ("view" or "status" or "journal" or "codex" or "inspect" or "help"))
            {
                facts.Add(new RefusedFact("press continue to advance past the current page."));
                return facts;
            }
        }

        bool awaitingChoice = _state.PendingMenu is not null || _state.PendingCheck is not null || _state.PendingPay is not null || Advancement.Pending is not null;
        if (awaitingChoice
            && words.Length == 1
            && int.TryParse(words[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int bareChoice))
        {
            words = ["choose", bareChoice.ToString(System.Globalization.CultureInfo.InvariantCulture)];
            verb = "choose";
        }

        bool canCancelAdvancement = Advancement.Pending is { AllowCancel: true } && verb == "cancel";
        if (awaitingChoice && !plainLook && !canCancelAdvancement && verb is not ("choose" or "view" or "status" or "journal" or "codex" or "inspect" or "help"))
        {
            facts.Add(new RefusedFact((_state.PendingCheck is not null || _state.PendingPay is not null)
                ? "choose a party member first (choose <n>)."
                : Advancement.Pending is { AllowCancel: true }
                    ? "choose an advancement option first (choose <n>, or cancel)."
                    : "choose an option first (choose <n>)."));
            return facts;
        }

        if (_state.PendingPrompt is not null && !plainLook && verb is not ("answer" or "cancel" or "leave" or "bye" or "view" or "status" or "journal" or "codex" or "inspect" or "help"))
        {
            facts.Add(new RefusedFact(Choices.PromptAllowsCancel(_state.PendingPrompt)
                ? "answer the prompt first (answer <text>, or cancel)."
                : "answer the prompt first (answer <text>)."));
            return facts;
        }

        bool answeringPendingChoice = awaitingChoice && (verb == "choose" || canCancelAdvancement);
        if (!answeringPendingChoice && OpenGate() is CommandGate gate && !OpenGateAdmitsVerb(gate, verb, plainLook, includeHelp: true))
        {
            facts.Add(new RefusedFact(gate.Refusal(Context(dice, facts))));
            return facts;
        }

        if (_state.PendingAsk is not null && !plainLook && verb is not ("ask" or "tell" or "topics" or "bye" or "leave" or "view" or "status" or "journal" or "codex" or "inspect" or "help"))
        {
            if (Asking.AcceptsFreeTextInput(_state.PendingAsk) || Asking.MatchesActiveTopic(command))
            {
                Asking.AskTopic(command, dice, facts, parsedKeyword: string.Join(" ", words));
                PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                return facts;
            }

            if (verb != "give" || !AreaObjects.CanAutoCloseAskForGive(command))
            {
                facts.Add(new RefusedFact("finish talking first: use ask <topic> or bye."));
                return facts;
            }
        }

        bool leavingPendingService = (verb == "leave" || verb == "bye" || verb == "cancel")
            && (OpenGate() is not null
                || _state.PendingAsk is not null
                || _state.PendingPrompt is not null);
        if (NeedsPartyToAct() && !leavingPendingService && !plainLook && verb is not ("status" or "choose" or "answer" or "journal" or "codex" or "inspect" or "help"))
        {
            facts.Add(new RefusedFact("the active party is empty; form a party at the tavern first."));
            return facts;
        }

        if (!ContinuousWorldDomain.IsActive(_state)
            && verb == "move" && words.Length == 2
            && words[1].ToLowerInvariant() is "north" or "south" or "east" or "west" or "forward" or "back" or "left" or "right" or "around")
        {
            words = [words[1]];
            verb = words[0].ToLowerInvariant();
        }

        bool outerExplorationCommand = _nestedCommandDepth == 0 && startedInExploration;
        if (outerExplorationCommand)
        {
            _flushedTurnUpkeepThisCommand = false;
            _pendingExplorationTurnUpkeep = CommandLikelyConsumesTurn(words, verb, Context(dice, facts));
        }

        string? previousRawCommand = CurrentRawCommand;
        CurrentRawCommand = command;
        try
        {
        CampaignContext commandContext = looksOnly ? new CampaignContext(this, dice, facts, scripts: false) : Context(dice, facts);
        if (!_rules.Domains.TryRun(words, commandContext, out bool domainCostsTime, static (gate, v) => OpenGateAdmitsVerb(gate, v)))
        {
            switch (verb)
            {
                case "talk":
                    Actors.Talk(words.Length > 1 ? string.Join(" ", words[1..]) : null, dice, facts);
                    PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    costsTime = true;
                    break;
                case "journal" when words.Length == 1:
                    ShowJournal(facts);
                    break;
                case "journal":
                    ShowCodex(string.Join(" ", words[1..]), facts);
                    break;
                case "codex":
                    ShowCodex(words.Length > 1 ? string.Join(" ", words[1..]) : null, facts);
                    break;
                case "act" when words.Length == 2:
                    Act(words[1], dice, facts);
                    costsTime = true;
                    break;
                case "leave" when words.Length == 1:
                    if (OpenGate() is CommandGate openGate)
                    {
                        openGate.Leave(Context(dice, facts));
                    }
                    else if (_state.PendingAsk is not null)
                    {
                        Asking.LeaveAsk(dice, facts);
                        PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    }
                    else if (_state.PendingPrompt is not null)
                    {
                        Choices.CancelPrompt(dice, facts);
                        PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    }
                    else
                    {
                        facts.Add(new RefusedFact("there is nothing open to leave."));
                    }
                    break;
                case "tick" when words.Length == 1:
                    Actors.Tick(1, dice, facts);
                    break;
                case "tick" when words.Length == 2 && int.TryParse(words[1], out int tickCount) && tickCount >= 1:
                    Actors.Tick(tickCount, dice, facts);
                    break;
                case "status" when words.Length == 1:
                    facts.Add(PartyStatus.Status());
                    if (Advancement.CurrentMenu() is MenuFact advMenu)
                    {
                        facts.Add(advMenu);
                    }
                    else
                    {
                        OpenGate()?.Show(Context(dice, facts));
                    }

                    break;
                case "help":
                    ShowHelp(words.Length > 1 ? string.Join(" ", words[1..]) : null, facts);
                    break;
                default:
                    if (words.Length == 1 && TryRunCampaignAction(words[0], dice, facts))
                    {
                        costsTime = true;
                        break;
                    }

                    if (words.Length >= 2 && Domains.Systemic.SystemicDomain.TryDispatch(this, verb, string.Join(" ", words[1..]), dice) is List<PlayFact> systemicFacts)
                    {
                        facts.AddRange(systemicFacts);
                        PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                        costsTime = true;
                        break;
                    }

                    if (words.Length >= 2 && InteractionDomain.IsIn(_rules.Domains) && AreaObjects.TryExecuteVerbNoun(command, dice, facts, reportNearMiss: true))
                    {
                        PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                        costsTime = verb != "look";
                        break;
                    }

                    if (verb == "use" && words.Length >= 2 && InteractionDomain.IsIn(_rules.Domains)
                        && Interactions.TryInteract(string.Join(" ", words[1..]), dice, facts, quietRefusal: true))
                    {
                        PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                        costsTime = true;
                        break;
                    }

                    if (words.Length >= 2 && Domains.Systemic.SystemicDomain.ExplainRefusal(this, verb, string.Join(" ", words[1..]), out SystemicNoMatchingRule? noMatch) is string systemicRefusal)
                    {
                        if (_nestedCommandDepth == 0 && noMatch is not null)
                        {
                            LastSystemicNoMatchingRule = noMatch;
                        }

                        facts.Add(new RefusedFact(systemicRefusal));
                        break;
                    }

                    if (_nestedCommandDepth == 0)
                    {
                        LastCommandMissedParser = true;
                    }

                    facts.Add(new RefusedFact(FormatUnknownCommandRefusal(command, verb)));
                    break;
            }
        }
        else
        {
            costsTime = domainCostsTime;
        }

        if (looksOnly)
        {
            return facts;
        }

        rest = new CommandRest(command, startedInExploration, costsTime) { Passed = _nestedCommandDepth > 0 };
        RunRest(rest, dice, facts);
        return facts;
        }
        finally
        {
            CurrentRawCommand = previousRawCommand;
            if (outerExplorationCommand)
            {
                _pendingExplorationTurnUpkeep = false;
                _flushedTurnUpkeepThisCommand = false;
            }
        }
    }

    private List<PlayFact>? TryRunScriptViewCommand(string command)
    {
        string[] words = SplitWords(command);
        if (words.Length == 0 || !string.Equals(words[0], "view", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (words.Length > 2)
        {
            return null;
        }

        IReadOnlyList<(string Module, string View)> allViews = _rules.Scripts?.AllViews() ?? [];
        if (words.Length == 1)
        {
            if (allViews.Count == 0)
            {
                return [new TextFact("No script project() views are registered.")];
            }

            return [new TextFact($"Views: {string.Join(", ", allViews.Select(entry => $"{entry.Module}:{entry.View}"))}. Run `view <name>` to inspect raw projected JSON.")];
        }

        string rawArg = words[1];
        // Never shadow `view <member>` when the argument matches a party member.
        if (TryResolveMemberToken(_state.Party, rawArg, out _))
        {
            return null;
        }

        bool explicitPrefix = rawArg.StartsWith(Panels.ViewSourcePrefix, StringComparison.Ordinal);
        string lookup = explicitPrefix ? rawArg[Panels.ViewSourcePrefix.Length..] : rawArg;
        int colon = lookup.IndexOf(':', StringComparison.Ordinal);

        // Never shadow existing area-object `view <target>` aliases (e.g. `view mirror`) with an
        // unqualified project() name; explicit `view view:<name>` and `view <module>:<name>` always target the view.
        if (!explicitPrefix
            && colon < 0
            && !_state.Ended
            && InteractionDomain.IsIn(_rules.Domains)
            && AreaObjects.MatchesVerbNounTarget(command))
        {
            return null;
        }

        List<(string Module, string View)> matches = colon > 0
            ? allViews.Where(entry => string.Equals(entry.Module, lookup[..colon], StringComparison.Ordinal)
                && string.Equals(entry.View, lookup[(colon + 1)..], StringComparison.Ordinal)).ToList()
            : allViews.Where(entry => string.Equals(entry.View, lookup, StringComparison.Ordinal)).ToList();

        if (matches.Count == 0)
        {
            if (!explicitPrefix)
            {
                // Preserve non-view verbs/aliases such as `view mirror` in adventure areas.
                return null;
            }

            string available = allViews.Count == 0
                ? "(none)"
                : string.Join(", ", allViews.Select(entry => $"{entry.Module}:{entry.View}"));
            return [new RefusedFact($"No script project() view named '{lookup}'. Views: {available}.")];
        }

        if (matches.Count > 1)
        {
            return [new RefusedFact($"View name '{lookup}' is ambiguous across modules ({string.Join(", ", matches.Select(m => $"{m.Module}:{m.View}"))}). Qualify it as module:view.")];
        }

        (string modId, string viewName) = matches[0];
        List<PlayFact> facts = [];
        CampaignContext readOnlyContext = new(this, null, facts);
        JsonElement? projected = _rules.Scripts!.ProjectView(readOnlyContext, modId, viewName);
        if (!facts.Any(fact => fact is ScriptFailedFact))
        {
            facts.Add(new ScriptViewFact(modId, viewName, projected ?? Kernel.Scripts.ScriptSchema.NullElement));
        }

        return facts;
    }

    private bool NeedsPartyToAct() =>
        PartyDomain.IsIn(_rules.Domains)
        && PartyDomain.SizeOf(_state.Campaign).Min > 0
        && _state.Party.Count == 0
        && _state.Domains.Find(TavernDomain.Section)?.Open is null;

    private List<PlayFact>? TryRunZeroCostScriptCommand(string command)
    {
        if (_state.Ended
            || _state.PendingCombat is not null
            || IsAwaitingInput()
            || NeedsPartyToAct())
        {
            return null;
        }

        string[] words = SplitWords(command);
        if (words.Length == 0)
        {
            return null;
        }

        string verb = words[0].ToLowerInvariant();
        if (_rules.Scripts?.IsZeroCostCommand(verb) != true)
        {
            return null;
        }

        List<PlayFact> facts = [];
        CampaignContext diceFreeContext = new(this, null, facts);
        _rules.Scripts.TryRunCommand(words, diceFreeContext, out _);
        return facts;
    }

    /// <summary>
    /// Context-filtered gameplay command syntaxes relevant to the current gate, area mode,
    /// and loaded campaign content. Used by <c>help</c>, the play console, and input routing.
    /// </summary>
    public IReadOnlyList<string> ContextualCommandList()
    {
        List<string> entries = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        void Add(string syntax)
        {
            if (seen.Add(syntax))
            {
                entries.Add(syntax);
            }
        }

        if (_state.PendingCombat is not null)
        {
            Add("status");
            Add("look");
            Add("help [command|all]");
            return entries;
        }

        if (_state.PendingMenu is not null || _state.PendingCheck is not null || _state.PendingPay is not null || Advancement.Pending is not null)
        {
            Add("choose <n>");
            if (Advancement.Pending is { AllowCancel: true })
            {
                Add("cancel");
            }

            if (CurrentViews().Count > 0)
            {
                Add("view <member>");
            }

            Add("status");
            Add("look");
            Add("help [command|all]");
            return entries;
        }

        if (_state.PendingPrompt is not null)
        {
            Add("answer <text>");
            Add("cancel");
            AddAdmittedVerbSyntaxes(OpenGateAlwaysAdmittedVerbs, Add);

            Add("look");
            Add("help [command|all]");
            return entries;
        }

        if (OpenGate() is CommandGate gate)
        {
            bool hasOwnerCommands = _rules.Domains.CommandEntries.Any(e =>
                StringComparer.OrdinalIgnoreCase.Equals(e.Owner, gate.Kind) && gate.Verbs.Contains(e.Command.Verb));
            foreach ((string owner, ICommand cmd) in _rules.Domains.CommandEntries)
            {
                if (!gate.Verbs.Contains(cmd.Verb))
                {
                    continue;
                }

                if (hasOwnerCommands && !StringComparer.OrdinalIgnoreCase.Equals(owner, gate.Kind))
                {
                    continue;
                }

                foreach (string syntax in cmd.Syntax)
                {
                    Add(syntax);
                }
            }

            AddAdmittedVerbSyntaxes(OpenGateAlwaysAdmittedVerbs, Add);

            Add("look");
            Add("help [command|all]");
            return entries;
        }

        if (_state.PendingAsk is not null)
        {
            Add("ask <topic>");
            Add("ask <name> about <topic>");
            Add("tell <topic>");
            Add("tell <name> about <topic>");
            Add("topics");
            Add("bye");
            AddAdmittedVerbSyntaxes(OpenGateAlwaysAdmittedVerbs, Add);

            Add("look");
            Add("help [command|all]");
            return entries;
        }

        HelpFilterContext ctx = CaptureHelpFilterContext();
        foreach ((string owner, ICommand cmd) in _rules.Domains.CommandEntries)
        {
            if (!IsCommandRelevant(owner, cmd.Verb, ctx))
            {
                continue;
            }

            foreach (string syntax in cmd.Syntax)
            {
                if (owner == "interaction" && cmd.Verb is "ask" or "tell" && !syntax.Contains("about", StringComparison.Ordinal))
                {
                    continue;
                }

                Add(syntax);
            }
        }

        foreach (string syntax in BuiltInCommandSyntax)
        {
            string verb = syntax.Split(' ')[0];
            if (IsBuiltInRelevant(verb, ctx))
            {
                Add(syntax);
            }
        }

        return entries;
    }

    /// <summary>
    /// Static module-level relevant built-in gameplay command verbs for <c>tales schema --module</c>,
    /// derived from loaded ruleset/campaign definitions without requiring a live session.
    /// </summary>
    public static IReadOnlyList<string> RelevantVerbsFor(RuleSet rules, DomainRegistry domains)
    {
        List<Definition> areas = rules.OfType(DefinitionTypes.Area).ToList();
        Definition? campaign = rules.OfType(DefinitionTypes.Campaign).FirstOrDefault();
        bool hasParty = campaign is null
            ? (rules.OfType(DefinitionTypes.Class).Any()
                || rules.OfType(DefinitionTypes.Race).Any()
                || rules.OfType(DefinitionTypes.Character).Any())
            : PartyDomain.SizeOf(campaign).Max > 0;
        bool multiMemberParty = campaign is null ? hasParty : PartyDomain.SizeOf(campaign).Max > 1;
        bool isContinuous = areas.Any(a => a.Json.TryGetProperty("continuous", out _));
        bool isGrid = areas.Count == 0 || areas.Any(a => !a.Json.TryGetProperty("continuous", out _));
        bool isTactics = rules.OfType(TacticsTypes.Tactics).Any();
        bool isPlaceMesh = areas.Any(a => a.Json.TryGetProperty("place_mesh", out _));
        bool hasClock = isTactics || isContinuous || areas.Any(a => a.Json.TryGetProperty("clock", out _));
        bool hasSpells = hasParty && rules.OfType(DefinitionTypes.Spell).Any();
        bool hasSkills = hasParty && (rules.OfType(SkillsDomain.SkillType).Any()
            || rules.OfType(DefinitionTypes.Advancement).Any(a => a.Json.TryGetProperty("skills", out _) || a.Json.TryGetProperty("promotions", out _)));
        bool hasItems = rules.OfType(DefinitionTypes.Item).Any();
        bool hasRecipes = rules.OfType(CraftingDomain.Recipe).Any();
        bool hasClassesOrAdvancement = hasParty && (rules.OfType(DefinitionTypes.Class).Any() || rules.OfType(DefinitionTypes.Advancement).Any());
        bool hasActors = rules.OfType(DefinitionTypes.Character).Any(character => character.TryGet("position", out _))
            || rules.OfType(DefinitionTypes.Party).Any();
        bool hasObjects = areas.Any(a => a.Json.TryGetProperty("objects", out JsonElement el) && el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0);
        bool hasInteractables = areas.Any(a => a.Json.TryGetProperty("interactables", out JsonElement el) && el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0);
        bool hasInteractiveCells = areas.Any(a =>
            (a.Json.TryGetProperty("cells", out JsonElement cel) && cel.ValueKind == JsonValueKind.Array && cel.GetArrayLength() > 0)
            || (a.Json.TryGetProperty("triggers", out JsonElement tel) && tel.ValueKind == JsonValueKind.Array && tel.GetArrayLength() > 0)
            || (a.Json.TryGetProperty("doors", out JsonElement del) && del.ValueKind == JsonValueKind.Array && del.GetArrayLength() > 0));
        bool hasDoorsOrSearch = areas.Any(a => a.Json.TryGetProperty("doors", out _) || a.Json.TryGetProperty("search", out _)) || hasObjects;
        bool hasTilemap = areas.Any(a => a.Json.TryGetProperty("tilemap", out _));
        bool hasSystemic = rules.OfType(SystemicDefinitions.Interaction).Any() || rules.OfType(SystemicDefinitions.Stimulus).Any();
        bool hasCampaignActions = campaign?.Json.TryGetProperty("actions", out JsonElement actEl) == true && actEl.ValueKind == JsonValueKind.Array && actEl.GetArrayLength() > 0;
        bool hasCodex = campaign?.Json.TryGetProperty("codex", out _) == true;
        bool hasJournal = hasCodex || rules.OfType(DefinitionTypes.Event).Any(e => e.Json.TryGetProperty("journal", out _));
        bool hasTransport = rules.OfType(DefinitionTypes.Transport).Any();
        bool hasContainers = hasItems && rules.OfType(DefinitionTypes.Item).Any(i => i.Json.TryGetProperty("container", out _));
        bool hasFormation = isTactics && (multiMemberParty || rules.OfType(TacticsFormations.Formation).Any());
        bool has3dCamera = isContinuous || isPlaceMesh || areas.Any(a => a.Json.TryGetProperty("camera", out _));
        bool hasViews = rules.OfType(DefinitionTypes.Event).Any(e => e.Json.TryGetProperty("views", out _));

        HelpFilterContext ctx = new(
            HasParty: hasParty,
            MultiMemberParty: multiMemberParty,
            IsContinuous: isContinuous,
            HasGrid: isGrid && GridWorldDomain.IsIn(domains),
            IsTactics: isTactics,
            IsPlaceMesh: isPlaceMesh,
            HasLamps: areas.Any(a => a.Json.TryGetProperty("lights", out _)),
            HasClock: hasClock,
            HasSpells: hasSpells,
            HasSkills: hasSkills,
            HasItems: hasItems,
            HasRecipes: hasRecipes,
            HasClassesOrAdvancement: hasClassesOrAdvancement,
            HasActors: hasActors,
            HasObjects: hasObjects,
            HasInteractables: hasInteractables,
            HasInteractiveCells: hasInteractiveCells,
            HasDoorsOrSearch: hasDoorsOrSearch,
            HasTilemap: hasTilemap,
            HasSystemic: hasSystemic,
            HasCampaignActions: hasCampaignActions,
            HasCodex: hasCodex,
            HasJournal: hasJournal,
            HasTransport: hasTransport,
            HasContainers: hasContainers,
            HasFormation: hasFormation,
            Has3dCamera: has3dCamera,
            HasViews: hasViews);

        // Include gated town-service verbs in static module schema only if the campaign actually defines that event kind.
        HashSet<string> definedEventKinds = rules.OfType(DefinitionTypes.Event)
            .Where(e => e.Json.TryGetProperty("kind", out JsonElement k) && k.ValueKind == JsonValueKind.String)
            .Select(e => e.Json.GetProperty("kind").GetString()!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        List<string> verbs = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string owner, ICommand cmd) in domains.CommandEntries)
        {
            bool relevant = owner switch
            {
                "shop" => definedEventKinds.Contains("shop"),
                "temple" => definedEventKinds.Contains("temple"),
                "training" => definedEventKinds.Contains("training"),
                "tavern" => definedEventKinds.Contains("tavern"),
                "vault" => definedEventKinds.Contains("vault"),
                "travel_service" => definedEventKinds.Contains("travel_service") || definedEventKinds.Contains("travel"),
                "choices" => definedEventKinds.Contains("choice") || definedEventKinds.Contains("prompt") || definedEventKinds.Contains("menu"),
                _ => IsCommandRelevant(owner, cmd.Verb, ctx),
            };

            if (relevant && seen.Add(cmd.Verb))
            {
                verbs.Add(cmd.Verb);
            }
        }

        foreach (string syntax in BuiltInCommandSyntax)
        {
            string verb = syntax.Split(' ')[0];
            if (IsBuiltInRelevant(verb, ctx) && seen.Add(verb))
            {
                verbs.Add(verb);
            }
        }

        return verbs;
    }

    private sealed record HelpFilterContext(
        bool HasParty,
        bool MultiMemberParty,
        bool IsContinuous,
        bool HasGrid,
        bool IsTactics,
        bool IsPlaceMesh,
        bool HasLamps,
        bool HasClock,
        bool HasSpells,
        bool HasSkills,
        bool HasItems,
        bool HasRecipes,
        bool HasClassesOrAdvancement,
        bool HasActors,
        bool HasObjects,
        bool HasInteractables,
        bool HasInteractiveCells,
        bool HasDoorsOrSearch,
        bool HasTilemap,
        bool HasSystemic,
        bool HasCampaignActions,
        bool HasCodex,
        bool HasJournal,
        bool HasTransport,
        bool HasContainers,
        bool HasFormation,
        bool Has3dCamera,
        bool HasViews);

    private HelpFilterContext CaptureHelpFilterContext()
    {
        (int _, int partyMax) = PartyDomain.SizeOf(_state.Campaign);
        bool hasParty = _state.Party.Count > 0 || partyMax > 0;
        bool multiMemberParty = _state.Party.Count > 1 || partyMax > 1;
        bool isContinuous = ContinuousWorldDomain.IsActive(_state);
        bool isTactics = TacticsArea.Find(_rules, _state.Area.QualifiedId) is not null;
        bool isPlaceMesh = _state.Area.Json.TryGetProperty("place_mesh", out _);
        bool hasClock = EvaluateClock(_state.Area).RunsClock || isTactics || isContinuous;
        bool hasGrid = !isContinuous && GridWorldDomain.IsIn(_rules.Domains);
        bool hasSpells = hasParty && _rules.OfType(DefinitionTypes.Spell).Any();
        bool hasSkills = hasParty && (_rules.OfType(SkillsDomain.SkillType).Any()
            || _rules.OfType(DefinitionTypes.Advancement).Any(a => a.Json.TryGetProperty("skills", out _) || a.Json.TryGetProperty("promotions", out _)));
        bool hasItems = _rules.OfType(DefinitionTypes.Item).Any() || _state.Inventory.Copies.Any() || _state.FloorItems.Count > 0;
        bool hasRecipes = _rules.OfType(CraftingDomain.Recipe).Any();
        bool hasClassesOrAdvancement = hasParty && (_rules.OfType(DefinitionTypes.Class).Any() || _rules.OfType(DefinitionTypes.Advancement).Any());
        bool hasActors = (_state.Area.Json.TryGetProperty(AreaCharacters.FieldName, out JsonElement written) && written.GetArrayLength() > 0)
            || Actors.InArea(_state.Area).Count > 0;
        bool hasObjects = (_state.Area.Json.TryGetProperty("objects", out JsonElement oEl) && oEl.ValueKind == JsonValueKind.Array && oEl.GetArrayLength() > 0)
            || Board.AllInArea(_state.Area).Count > 0;
        bool hasInteractables = _state.Area.Json.TryGetProperty("interactables", out JsonElement iEl) && iEl.ValueKind == JsonValueKind.Array && iEl.GetArrayLength() > 0;
        bool hasInteractiveCells = (_state.Area.Json.TryGetProperty("cells", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Array && cEl.GetArrayLength() > 0)
            || (_state.Area.Json.TryGetProperty("triggers", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Array && tEl.GetArrayLength() > 0)
            || (_state.Area.Json.TryGetProperty("doors", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Array && dEl.GetArrayLength() > 0);
        bool hasDoorsOrSearch = _state.Area.Json.TryGetProperty("doors", out _) || _state.Area.Json.TryGetProperty("search", out _) || hasObjects;
        bool hasTilemap = _state.Area.Json.TryGetProperty("tilemap", out _);
        bool hasSystemic = _rules.OfType(SystemicDefinitions.Interaction).Any() || _rules.OfType(SystemicDefinitions.Stimulus).Any();
        bool hasCampaignActions = _state.Campaign.Json.TryGetProperty("actions", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.Array && actEl.GetArrayLength() > 0;
        bool hasCodex = _state.Campaign.Json.TryGetProperty("codex", out _);
        bool hasJournal = hasCodex || _rules.OfType(DefinitionTypes.Event).Any(e => e.Json.TryGetProperty("journal", out _));
        bool hasTransport = _state.Transport is not null || _rules.OfType(DefinitionTypes.Transport).Any();
        bool hasContainers = hasItems && _rules.OfType(DefinitionTypes.Item).Any(i => i.Json.TryGetProperty("container", out _));
        bool hasFormation = isTactics && (multiMemberParty || _rules.OfType(TacticsFormations.Formation).Any());
        bool has3dCamera = isContinuous || isPlaceMesh || _state.Area.Json.TryGetProperty("camera", out _);
        bool hasViews = CurrentViews().Count > 0;

        return new HelpFilterContext(
            hasParty,
            multiMemberParty,
            isContinuous,
            hasGrid,
            isTactics,
            isPlaceMesh,
            _state.Area.Json.TryGetProperty("lights", out _) || VoxelKitDomain.LightsOf(this, _state.Area).Any(),
            hasClock,
            hasSpells,
            hasSkills,
            hasItems,
            hasRecipes,
            hasClassesOrAdvancement,
            hasActors,
            hasObjects,
            hasInteractables,
            hasInteractiveCells,
            hasDoorsOrSearch,
            hasTilemap,
            hasSystemic,
            hasCampaignActions,
            hasCodex,
            hasJournal,
            hasTransport,
            hasContainers,
            hasFormation,
            has3dCamera,
            hasViews);
    }

    private static bool IsCommandRelevant(string owner, string verb, HelpFilterContext ctx) => owner switch
    {
        "vault" or "shop" or "temple" or "training" or "tavern" or "travel_service" or "choices" => false,
        "continuous" => ctx.IsContinuous,
        "world_interaction" => ctx.IsContinuous || ctx.HasInteractables,
        "place_mesh" => ctx.IsPlaceMesh || (verb == "light" && ctx.HasLamps),
        "tactics" => ctx.IsTactics && (verb != "formation" || ctx.HasFormation),
        "grid" => ctx.HasGrid && (verb != "dismount" || ctx.HasTransport),
        "automap" => ctx.HasGrid,
        "spells" => ctx.HasSpells,
        "skills" => ctx.HasSkills,
        "crafting" => ctx.HasRecipes,
        "equipment" => ctx.HasParty && ctx.HasItems && (verb is not ("stow" or "unpack" or "contents") || ctx.HasContainers),
        "hotbar" => ctx.HasParty && verb != "ui-drop" && (verb != "quickspell" || ctx.HasSpells),
        "party" => ctx.HasParty && verb switch
        {
            "reorder" => ctx.MultiMemberParty,
            "view" => ctx.HasViews,
            "level" or "milestone" or "improve" or "former" => ctx.HasClassesOrAdvancement,
            _ => true,
        },
        "actors" => ctx.HasActors,
        "events" => ctx.HasCampaignActions,
        "clock" => ctx.HasClock,
        "systemic" => ctx.HasSystemic,
        "world_camera" => ctx.Has3dCamera,
        "interaction" => verb switch
        {
            "topics" or "bye" => false,
            "ask" or "tell" => ctx.HasActors,
            "cast" => ctx.HasSpells && (ctx.HasObjects || ctx.HasInteractables || ctx.HasActors),
            "use" or "give" => ctx.HasParty && ctx.HasItems && (ctx.HasObjects || ctx.HasInteractables || ctx.HasActors),
            _ => ctx.HasObjects || ctx.HasInteractables || ctx.HasInteractiveCells,
        },
        "features" => verb switch
        {
            "drop" or "take" or "pickup" or "get" or "grab" or "throw" => ctx.HasParty && ctx.HasItems,
            "eye" => ctx.HasSpells,
            "map" => ctx.HasGrid,
            "click" => ctx.HasObjects || ctx.HasTilemap,
            "search" or "open" or "pick" or "force" => ctx.HasDoorsOrSearch || (ctx.HasGrid && ctx.HasParty),
            _ => true,
        },
        _ => true,
    };

    private static bool IsBuiltInRelevant(string verb, HelpFilterContext ctx) => verb switch
    {
        "status" or "help" => true,
        "talk" => ctx.HasActors,
        "act" => ctx.HasCampaignActions,
        "journal" => ctx.HasJournal || ctx.HasParty,
        "codex" => ctx.HasCodex,
        "leave" => false,
        "tick" => ctx.HasGrid || ctx.HasClock || ctx.HasActors,
        "wait" or "pause" or "resume" or "superhot" or "hold" or "release" => ctx.HasClock,
        _ => true,
    };

    /// <summary>Module-added command forms (<c>addCommandForm</c>) visible in the current gate (or all when <paramref name="all"/> is true).</summary>
    public IReadOnlyList<ScriptCommandFormInfo> ActiveCommandForms(bool all)
    {
        IReadOnlyList<ScriptCommandFormInfo>? forms = _rules.Scripts?.CommandForms;
        if (forms is null || forms.Count == 0)
        {
            return [];
        }

        if (all)
        {
            return forms;
        }

        string? activeGate = CurrentGateName();
        return forms
            .Where(form =>
            {
                if (activeGate is null)
                {
                    return form.Gate is null
                        || string.Equals(form.Gate, "any", StringComparison.OrdinalIgnoreCase);
                }

                if (string.Equals(form.Gate, activeGate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                return string.Equals(form.Gate, "any", StringComparison.OrdinalIgnoreCase)
                    && CurrentGateAdmitsVerb(form.Verb);
            })
            .ToList();
    }

    /// <summary>Verbs always admitted while a domain command gate (shop, temple, tavern, vault, ...) is open, alongside the gate's own verbs and plain <c>look</c>.</summary>
    private static readonly string[] OpenGateAlwaysAdmittedVerbs =
    [
        "leave",
        "view",
        "status",
        "journal",
        "codex",
        "inspect",
    ];

    private void AddAdmittedVerbSyntaxes(IEnumerable<string> verbs, Action<string> add)
    {
        foreach (string verb in verbs)
        {
            foreach ((_, ICommand cmd) in _rules.Domains.CommandEntries)
            {
                if (StringComparer.OrdinalIgnoreCase.Equals(cmd.Verb, verb))
                {
                    foreach (string syntax in cmd.Syntax)
                    {
                        add(syntax);
                    }
                }
            }

            foreach (string syntax in BuiltInCommandSyntax)
            {
                int sep = syntax.IndexOf(' ');
                string syntaxVerb = sep < 0 ? syntax : syntax[..sep];
                if (StringComparer.OrdinalIgnoreCase.Equals(syntaxVerb, verb))
                {
                    add(syntax);
                }
            }
        }
    }

    internal static bool OpenGateAdmitsVerb(CommandGate gate, string verb, bool plainLook = false, bool includeHelp = false) =>
        plainLook
        || gate.Verbs.Contains(verb)
        || OpenGateAlwaysAdmittedVerbs.Contains(verb, StringComparer.OrdinalIgnoreCase)
        || (includeHelp && StringComparer.OrdinalIgnoreCase.Equals(verb, "help"));

    private bool CurrentGateAdmitsVerb(string verb)
    {
        if (Advancement.Pending is not null)
        {
            if (Advancement.Pending.AllowCancel && verb == "cancel")
            {
                return true;
            }

            return verb is "choose" or "view" or "status" or "journal" or "codex" or "inspect";
        }

        if (OpenGate() is CommandGate gate)
        {
            return OpenGateAdmitsVerb(gate, verb);
        }

        if (_state.PendingMenu is not null || _state.PendingCheck is not null || _state.PendingPay is not null || Advancement.Pending is not null)
        {
            if (Advancement.Pending is { AllowCancel: true } && verb == "cancel")
            {
                return true;
            }

            return verb is "choose" or "view" or "status" or "journal" or "codex" or "inspect";
        }

        if (_state.PendingPrompt is not null)
        {
            return verb is "answer" or "cancel" or "leave" or "bye" or "view" or "status" or "journal" or "codex" or "inspect";
        }

        if (_state.PendingAsk is not null)
        {
            return verb is "ask" or "tell" or "topics" or "bye" or "leave" or "view" or "status" or "journal" or "codex" or "inspect";
        }

        if (_state.PendingCombat is not null)
        {
            return verb is "status";
        }

        return true;
    }

    private string? CurrentGateName()
    {
        if (_state.PendingCombat is not null)
        {
            return "combat";
        }

        if (Advancement.Pending is not null)
        {
            return "advancement";
        }

        if (OpenGate() is CommandGate gate)
        {
            return gate.Kind;
        }

        if (_state.PendingMenu is not null || _state.PendingCheck is not null || _state.PendingPay is not null)
        {
            return "choice";
        }

        if (_state.PendingPrompt is not null)
        {
            return "prompt";
        }

        if (_state.PendingAsk is not null)
        {
            return "ask";
        }

        return null;
    }

    /// <summary>Formats visible module script commands with optional usage/description metadata for help output.</summary>
    public static IReadOnlyList<string> FormatScriptCommands(ScriptSet? scripts)
    {
        if (scripts is null || scripts.Modules.Count == 0)
        {
            return [];
        }

        List<string> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string verb in ScriptCommandVerbs(scripts))
        {
            if (!seen.Add(verb))
            {
                continue;
            }

            ScriptCommandInfo? help = scripts.Modules
                .Where(m => m.CommandHelp.ContainsKey(verb))
                .Select(m => m.CommandHelp[verb])
                .FirstOrDefault();
            if (help is null)
            {
                result.Add(verb);
            }
            else if (!string.IsNullOrWhiteSpace(help.Usage) && !string.IsNullOrWhiteSpace(help.Description))
            {
                result.Add($"{help.Usage} ({help.Description})");
            }
            else if (!string.IsNullOrWhiteSpace(help.Description))
            {
                result.Add($"{verb} ({help.Description})");
            }
            else if (!string.IsNullOrWhiteSpace(help.Usage))
            {
                result.Add(help.Usage);
            }
            else
            {
                result.Add(verb);
            }
        }

        return result;
    }

    private void ShowHelp(string? topic, List<PlayFact> facts)
    {
        IReadOnlyList<string> scriptSummaries = FormatScriptCommands(_rules.Scripts);
        if (string.IsNullOrWhiteSpace(topic))
        {
            IReadOnlyList<string> contextual = ContextualCommandList();
            facts.Add(new TextFact($"Commands: {string.Join(", ", contextual)}."));
            if (scriptSummaries.Count > 0)
            {
                facts.Add(new TextFact($"Module commands: {string.Join("; ", scriptSummaries)}."));
            }

            IReadOnlyList<ScriptCommandFormInfo> activeForms = ActiveCommandForms(all: false);
            if (activeForms.Count > 0)
            {
                facts.Add(new TextFact($"Module command forms: {string.Join("; ", activeForms.Select(f => $"{f.Syntax} ({f.Description})"))}."));
            }

            facts.Add(new TextFact("Type 'help <command>' for usage and details, or 'help all' to list every registered command."));
            return;
        }

        string query = topic.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
        if (query == "all")
        {
            facts.Add(new TextFact($"All commands: {CommandListFor(_rules.Domains)}."));
            if (scriptSummaries.Count > 0)
            {
                facts.Add(new TextFact($"Module commands: {string.Join("; ", scriptSummaries)}."));
            }

            IReadOnlyList<ScriptCommandFormInfo> allForms = ActiveCommandForms(all: true);
            if (allForms.Count > 0)
            {
                facts.Add(new TextFact($"Module command forms: {string.Join("; ", allForms.Select(f => f.Gate is null ? $"{f.Syntax} ({f.Description})" : $"{f.Syntax} [{f.Gate}] ({f.Description})"))}."));
            }

            facts.Add(new TextFact("Type 'help <command>' for usage and details on a specific command."));
            return;
        }
        (List<string> syntaxes, List<string> descriptions) = SyntaxesForVerb(_rules.Domains, query);
        List<ScriptCommandFormInfo> extraForms = _rules.Scripts?.CommandForms
            .Where(form => string.Equals(form.Verb, query, StringComparison.Ordinal))
            .ToList() ?? [];
        foreach (ScriptCommandFormInfo form in extraForms)
        {
            if (!syntaxes.Contains(form.Syntax, StringComparer.Ordinal))
            {
                syntaxes.Add(form.Syntax);
            }

            string desc = form.Gate is null
                ? $"{form.Description} (module '{form.ModuleId}')"
                : $"{form.Description} (module '{form.ModuleId}', gate: {form.Gate})";
            if (!descriptions.Contains(desc, StringComparer.Ordinal))
            {
                descriptions.Add(desc);
            }
        }

        if (syntaxes.Count > 0)
        {
            facts.Add(new TextFact($"Usage: {string.Join(" | ", syntaxes)}"));
            foreach (string description in descriptions)
            {
                facts.Add(new TextFact(description));
            }

            return;
        }

        ModuleScriptsLoaded? scriptOwner = _rules.Scripts?.Modules
            .FirstOrDefault(m => m.Commands.Contains(query));
        if (scriptOwner is not null)
        {
            scriptOwner.CommandHelp.TryGetValue(query, out ScriptCommandInfo? help);
            facts.Add(new TextFact($"Usage: {help?.Usage ?? $"{query} [args...]"}"));
            facts.Add(new TextFact(help?.Description ?? $"Module script command registered by '{scriptOwner.Id}'."));
            return;
        }

        List<string> suggestions = ClosestVerbs(_rules.Domains, _rules.Scripts, query);
        if (suggestions.Count > 0)
        {
            facts.Add(new RefusedFact($"No command named '{query}'. Did you mean: {string.Join(", ", suggestions)}? Type 'help' to list all commands."));
        }
        else
        {
            facts.Add(new RefusedFact($"No command named '{query}'. Type 'help' to list all commands."));
        }
    }

    private string FormatUnknownCommandRefusal(string command, string verb)
    {
        if (string.IsNullOrEmpty(verb))
        {
            return "No command given. Type 'help' for all commands.";
        }

        (List<string> syntaxes, _) = SyntaxesForVerb(_rules.Domains, verb);
        if (syntaxes.Count > 0)
        {
            return $"'{command}' is not a valid '{verb}' command. Usage: {string.Join(" | ", syntaxes)}. Type 'help {verb}' for details.";
        }

        List<string> suggestions = ClosestVerbs(_rules.Domains, _rules.Scripts, verb);
        if (suggestions.Count > 0)
        {
            return $"'{command}' is not a command. Did you mean: {string.Join(", ", suggestions)}? Type 'help' for all commands.";
        }

        return $"'{command}' is not a command. Type 'help' for all commands.";
    }

    private static (List<string> Syntaxes, List<string> Descriptions) SyntaxesForVerb(DomainRegistry domains, string verb)
    {
        List<string> syntaxes = [];
        List<string> descriptions = [];
        HashSet<string> seenSyntax = new(StringComparer.Ordinal);
        HashSet<string> seenDesc = new(StringComparer.Ordinal);

        foreach (ICommand cmd in domains.Commands)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(cmd.Verb, verb))
            {
                continue;
            }

            foreach (string syntax in cmd.Syntax)
            {
                if (seenSyntax.Add(syntax))
                {
                    syntaxes.Add(syntax);
                }
            }

            if (!string.IsNullOrWhiteSpace(cmd.Description) && seenDesc.Add(cmd.Description))
            {
                descriptions.Add(cmd.Description);
            }
        }

        foreach (string syntax in BuiltInCommandSyntax)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(syntax.Split(' ')[0], verb) && seenSyntax.Add(syntax))
            {
                syntaxes.Add(syntax);
            }
        }

        if (StringComparer.OrdinalIgnoreCase.Equals(verb, "move") && GridWorldDomain.IsIn(domains))
        {
            string moveSyntax = "move <north|east|south|west|forward|back|left|right|around>";
            if (seenSyntax.Add(moveSyntax))
            {
                syntaxes.Add(moveSyntax);
            }
        }

        return (syntaxes, descriptions);
    }

    private static List<string> ClosestVerbs(DomainRegistry domains, ScriptSet? scripts, string verb)
    {
        if (string.IsNullOrWhiteSpace(verb))
        {
            return [];
        }

        HashSet<string> allVerbs = new(HostVerbsFor(domains), StringComparer.OrdinalIgnoreCase);
        foreach (string scriptVerb in ScriptCommandVerbs(scripts))
        {
            allVerbs.Add(scriptVerb);
        }
        List<(int Bucket, int Distance, string Candidate)> matches = [];
        foreach (string candidate in allVerbs)
        {
            bool prefix = verb.Length >= 2
                && (candidate.StartsWith(verb, StringComparison.OrdinalIgnoreCase)
                    || verb.StartsWith(candidate, StringComparison.OrdinalIgnoreCase));
            int distance = EditDistance(verb, candidate);
            int maxDist = verb.Length <= 3 ? 1 : 2;
            if (prefix || (distance <= maxDist && distance < Math.Max(verb.Length, candidate.Length)))
            {
                matches.Add((prefix ? 0 : 1, distance, candidate));
            }
        }

        return matches
            .OrderBy(m => m.Bucket)
            .ThenBy(m => m.Distance)
            .ThenBy(m => m.Candidate, StringComparer.Ordinal)
            .Take(5)
            .Select(m => m.Candidate)
            .ToList();
    }

    private static int EditDistance(string a, string b)
    {
        int m = a.Length;
        int n = b.Length;
        if (m == 0)
        {
            return n;
        }

        if (n == 0)
        {
            return m;
        }

        int[] prev = new int[n + 1];
        int[] curr = new int[n + 1];
        for (int j = 0; j <= n; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= m; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= n; j++)
            {
                int cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[n];
    }

    /// <summary>
    /// Returns <see langword="true"/> while the campaign is waiting on a modal menu, shop, temple, training, tavern, vault, conversation, or combat prompt.
    /// Commands and events wait for it; a fight counts from its first moment to its last.
    /// </summary>
    public bool IsAwaitingInput() => NeedsPlayer() || SettingOut;

    /// <summary>As <see cref="IsAwaitingInput"/>, but not when the party is only about to set out.</summary>
    internal bool NeedsPlayer() => _state.PendingCombat is not null || IsAsking();

    /// <summary>Whether the world stands still for the player: as <see cref="IsAwaitingInput"/>, except that a fight's turns play out on the clock.</summary>
    internal bool IsWorldHeld() => (_state.PendingCombat is not null && !Fights.Playing) || IsAsking();

    private bool IsAsking()
    {
        return _awaitingPageWait
            || _state.PendingMenu is not null
            || _state.PendingAsk is not null
            || _state.PendingCheck is not null
            || _state.PendingPay is not null
            || _state.PendingPrompt is not null
            || Advancement.Pending is not null
            || OpenGate() is not null;
    }

    internal void ClearPresentation()
    {
        _state.Picture = null;
        _state.ViewEvent = null;
        _state.ViewedCharacter = null;
    }

    /// <summary>Sets <paramref name="variable"/> in its scope (the campaign, or <paramref name="area"/> / the current area) and reports it.</summary>
    internal void SetVariable(Definition variable, Value value, List<PlayFact> facts, Definition? area = null)
    {
        bool areaScoped = variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area";
        SetVariable(variable.Id, areaScoped, value, facts, area);
    }

    /// <summary>Sets a variable by ID in its scope (the campaign, or <paramref name="area"/> / the current area) and reports it.</summary>
    internal void SetVariable(string variableId, bool areaScoped, Value value, List<PlayFact> facts, Definition? area = null)
    {
        (areaScoped ? _state.ValuesFor(area ?? _state.Area) : _state.Variables)[variableId] = value;
        facts.Add(new VariableFact(variableId, value));
    }

    /// <summary>
    /// Resolves the current expedition's member-specific perception. Results
    /// are stored on the existing Character objects, so duplicate names and
    /// character dismissal/rejoin do not need another identity table.
    /// </summary>
    private void ResolvePerception(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        string scope = evt.Json.GetProperty("scope").GetString()!;
        List<Character> all = _state.Party.Union(_state.Characters.AllCharacters.All).ToList();
        bool changedScope = all
            .Select(character => character.Perception?.Scope)
            .Where(existing => existing is not null)
            .Any(existing => !StringComparer.Ordinal.Equals(existing, scope));
        bool reset = evt.Json.TryGetProperty("reset", out JsonElement resetValue) && resetValue.GetBoolean();
        if (reset || changedScope)
        {
            foreach (Character character in all)
            {
                character.Perception = null;
            }
        }

        Definition check = _rules.Reference(evt, "$.check");
        Evaluator evaluator = new(_rules, dice);
        string successMode = evt.Json.GetProperty("success_mode").GetString()!;
        string failureMode = evt.Json.GetProperty("failure_mode").GetString()!;
        for (int index = 0; index < _state.Party.Count; index++)
        {
            Character character = _state.Party[index];
            if (character.Perception is PerceptionState { Scope: var existing } && StringComparer.Ordinal.Equals(existing, scope))
            {
                continue;
            }

            Creature creature = character.ToCreature();
            int before = dice.Rolls.Count;
            decimal modifier = evt.Json.TryGetProperty("modifier", out _)
                ? Located(evt, "$.modifier", () => evaluator.Evaluate(
                    _rules.Expression(evt, "$.modifier"),
                    Operations.Scope(creature)).Number)
                : 0;
            CheckResult result = Located(evt, "$.check", () => evaluator.Check(check, creature, null, modifier));
            string mode = result.Success ? successMode : failureMode;
            character.Perception = new PerceptionState(scope, mode);
            facts.Add(new PerceptionFact(index + 1, character.Name, scope, mode, result)
            {
                Rolls = dice.Rolls.Skip(before).ToList(),
            });
        }
    }

    /// <summary>The authored presentation alternatives on the current text event.</summary>
    public IReadOnlyList<ViewPresentation> CurrentViews()
    {
        return _state.ViewEvent is Definition eventDefinition ? ViewsOf(eventDefinition) : [];
    }

    /// <summary>The authored presentation matching a character's persisted mode.</summary>
    public ViewPresentation? ViewFor(Character character)
    {
        string? mode = character.Perception?.Mode;
        return mode is null ? null : CurrentViews().FirstOrDefault(view => StringComparer.Ordinal.Equals(view.Mode, mode));
    }

    private IReadOnlyList<ViewPresentation> ViewsOf(Definition eventDefinition)
    {
        if (!eventDefinition.Json.TryGetProperty("views", out JsonElement views) || views.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<ViewPresentation> result = [];
        int index = 0;
        foreach (JsonElement view in views.EnumerateArray())
        {
            Definition? picture = view.TryGetProperty("picture", out _)
                ? _rules.Reference(eventDefinition, $"$.views[{index}].picture")
                : null;
            result.Add(new ViewPresentation(view.GetProperty("mode").GetString()!, view.GetProperty("text").GetString()!, picture));
            index++;
        }

        return result;
    }

    internal ContinuousWorld Continuous => _continuous ??= new ContinuousWorld(this, new GridWorld(this));

    /// <summary>The active spatial world (continuous 3D over Engine <see cref="ISpatialBackend"/> for continuous areas, grid otherwise).</summary>
    public ISpatialWorld World => _world ??= OpenWorld();

    private ISpatialWorld OpenWorld()
    {
        SpatialWorld registered = _rules.Domains.World ?? throw new InvalidOperationException("No spatial world is registered.");
        if (registered.Id == GridWorldDomain.WorldId)
        {
            return Continuous;
        }

        return registered.Open(new CampaignContext(this, null, []));
    }

    /// <summary>Returns the active continuous spatial collision session for <paramref name="area"/> when a spatial backend is attached, else null.</summary>
    public ISpatialSession? ActiveCollisionSession(Definition area) =>
        SpatialBackend is not null && ContinuousWorldDomain.IsActive(_state)
            ? Continuous.SyncPlaceCollision(area, out _)
            : null;

    /// <summary>Whether the host fills a breakable area's collision session with its voxels (<see cref="VoxelSession"/>).</summary>
    public bool HostFillsVoxels
    {
        get;
        init
        {
            field = value;

            // A loaded state opens the world in the constructor, before this is known.
            _continuous?.ForgetConfigs();
        }
    }

    /// <summary>
    /// Whether collision-derived ground navigation rebuilds run off the update on an Engine worker
    /// (<c>ReplaceCollisionNavigation(Deferred: true)</c>). Enabled by the live Game host so entering
    /// an area or breaking walls never stalls the update; headless single-step callers stay synchronous.
    /// </summary>
    public bool DeferNavigation { get; set; }

    /// <summary>The collision session a breakable area's voxels stand in, for the host to fill and draw; null when the area draws its own.</summary>
    public ISpatialSession? VoxelSession(Definition area) =>
        SpatialBackend is not null && ContinuousAreaConfig.IsContinuous(area) && Continuous.ConfigOf(area).VoxelWalls > 0
            ? Continuous.SessionFor(area)
            : null;

    /// <summary>The voxels in <see cref="VoxelSession"/> changed, so ground navigation is out of date.</summary>
    public void VoxelsChanged() => Continuous.VoxelsChanged();

    /// <summary>Changes whenever static collision geometry in the active spatial session changes (rebuilds, doors, place_mesh revisions, voxel edits; #12876).</summary>
    public (int Rebuilds, int Doors, long Place, int Voxels) SpatialCollisionRevision =>
        _continuous is null ? default : (_continuous.FullCollisionRebuildCount, _continuous.DoorResidencyUpdateCount, _continuous.CollisionVersion.Place, _continuous.VoxelChanges);

    /// <summary>The way ground navigation takes between two places of the current area, for the console.</summary>
    public (List<WorldPoint> Way, string Outcome, double WorstMilliseconds) Route(double fromX, double fromY, double toX, double toY, uint budget) =>
        Continuous.Route(
            _state.Area,
            new WorldPoint(_state.Area.QualifiedId, fromX, fromY, Grid.GroundAt(_state.Area, fromX, fromY)),
            new WorldPoint(_state.Area.QualifiedId, toX, toY, Grid.GroundAt(_state.Area, toX, toY)),
            budget);

    /// <summary>How long the last ground navigation build held the update, in milliseconds.</summary>
    public double NavigationBuildMilliseconds => Continuous.NavigationBuildMilliseconds;

    public IReadOnlyList<double> NavigationBuilds => Continuous.NavigationBuilds;

    /// <summary>Releases any Engine-backed spatial collision session held by this runner.</summary>
    public void DisposeSpatial()
    {
        _continuous?.Dispose();
        _continuous = null;
        if (_world is IDisposable disposable)
        {
            disposable.Dispose();
        }

        _world = null;
    }

    /// <summary>The registered domain gate (a vault) holding the party, if one is open.</summary>
    internal CommandGate? OpenGate() => _rules.Domains.OpenGate(_state.Domains)?.Gate;

    /// <summary>The context registered domains run in for this command.</summary>
    internal CampaignContext Context(DiceRoller dice, List<PlayFact> facts) => new(this, dice, facts);

    private Creature? SelectedMemberCreature()
    {
        if (_state.Party.Count == 0)
        {
            return null;
        }

        int slot = Math.Clamp(_state.SelectedMember ?? 1, 1, _state.Party.Count);
        return _state.Party[slot - 1].ToCreature();
    }

    /// <summary>
    /// Evaluates a checked boolean expression of <paramref name="owner"/> (a
    /// cell's prop condition, say) against the campaign variables and clocks. It rolls
    /// nothing, so presentation can ask it at any time.
    /// </summary>
    public bool IsTrue(Definition owner, string path, Definition? scopeArea = null)
    {
        Evaluator evaluator = new(_rules, null);
        Definition area = scopeArea ?? (owner.Type == DefinitionTypes.Area ? owner : _state.Area);
        return Located(owner, path, () => evaluator.Evaluate(_rules.Expression(owner, path), Operations.Scope(SelectedMemberCreature(), area: area))).Boolean;
    }

    internal static string Fact(decimal value) => value.ToString("0.############", System.Globalization.CultureInfo.InvariantCulture);

    internal Value Evaluate(Definition owner, string path, DiceRoller? dice, Definition? scopeArea = null)
    {
        Evaluator evaluator = new(_rules, dice);
        Definition area = scopeArea ?? (owner.Type == DefinitionTypes.Area ? owner : _state.Area);
        return Located(owner, path, () => evaluator.Evaluate(_rules.Expression(owner, path), Operations.Scope(SelectedMemberCreature(), area: area)));
    }

    internal static T Located<T>(Definition owner, string path, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception exception) when (exception is ExpressionException or OverflowException)
        {
            string message = exception is OverflowException ? "A result is too large to be a number." : exception.Message;
            throw new RuleFailure(new ModuleDiagnostic("event.evaluate", message, owner.Module, owner.File, path));
        }
    }
}
