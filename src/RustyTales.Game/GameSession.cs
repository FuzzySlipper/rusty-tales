using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Domains.Tactics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Persistence;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game.Presentation;
using RustyTales.Inference;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Game;

internal enum Screen
{
    /// <summary>Pick a campaign or load a save.</summary>
    Title,

    /// <summary>A campaign module's own full-viewport title screen (New Game / Continue / Load / Options).</summary>
    CampaignTitle,

    /// <summary>Roll and equip a party for the opened campaign.</summary>
    Party,

    /// <summary>Play: the same text commands as <c>tales play</c> scripts.</summary>
    Play,

    /// <summary>A fight the last command started, played back; continue returns to play.</summary>
    Combat,
}

/// <summary>Lightweight persisted summary of a saved slot for campaign-filtered Continue/Load menus.</summary>
internal sealed record SaveSlotSummary(
    string Slot,
    string CampaignId,
    string CampaignName,
    string AreaName,
    string SavedAtUtc);

/// <summary>One message in local <see cref="PartyTable"/> chat (used for solo + external-agent companion play).</summary>
internal sealed record TableChatMessage(ulong Sequence, uint Member, string From, string Text);

/// <summary>
/// What the player is doing: the screen, the loaded module set, the party
/// being made and the running campaign. The product feeds it commands from
/// Engine input and publishes it as a projection; every rule decision is
/// Core's.
/// </summary>
internal sealed class GameSession(ModuleLibrary library)
{
    /// <summary>How many log lines the readout keeps; older lines scroll away.</summary>
    public const int LogLines = 60;

    /// <summary>How many local table chat lines the readout keeps.</summary>
    public const int TableChatLines = 100;

    private const string CharacterScope = "tales.character";

    private ulong _nextChatSequence;

    /// <summary>Local table chat history for solo + external-agent companion sessions.</summary>
    public List<TableChatMessage> TableChat { get; } = [];

    /// <summary>Appends a message to local <see cref="TableChat"/> and returns the stamped entry.</summary>
    public TableChatMessage AppendTableChat(uint member, string from, string text)
    {
        _nextChatSequence++;
        TableChatMessage entry = new(_nextChatSequence, member, from, text);
        TableChat.Add(entry);
        if (TableChat.Count > TableChatLines)
        {
            TableChat.RemoveRange(0, TableChat.Count - TableChatLines);
        }

        return entry;
    }

    private int _rolls;
    private int _draftRolls;
    private string? _draftCreationId;
    private Dictionary<string, decimal>? _draftScores;
    private int _shownCombatFacts;
    // Presentation cursor identity: a chained live fight starts a fresh fact
    // list even though the campaign command returns both fights together.
    private string? _shownCombatKey;
    private CombatObservation? _completedCombat;
    private PendingCombatState? _completedCombatMetadata;

    public Screen Screen { get; private set; } = Screen.Title;

    public List<CampaignChoice> Campaigns { get; private set; } = [];

    /// <summary>Workspace pack/load errors recorded during the most recent <see cref="Refresh"/> (preserved across <see cref="Open"/> so stale-container warnings stay visible in <see cref="Notes"/>; #12321).</summary>
    public IReadOnlyList<string> WorkspaceProblems { get; private set; } = [];

    /// <summary>The domains registered for this session (built-in plus any baked domains).</summary>
    public DomainRegistry Domains => library.Domains;

    /// <summary>Fetching, updating and removing published modules in the module library.</summary>
    public ModuleInstaller Installer { get; } = new(library);

    /// <summary>Monotonic turn tracker and opt-in loopback wake hook for external agent seats (#11365).</summary>
    public TurnWake Wake { get; } = new();

    /// <summary>Per-session command recorder for <c>tales.history</c> and <c>tales replay export</c> (#11491).</summary>
    public SessionRecorder Recorder { get; } = new();

    /// <summary>Incremental dirty-tracked cache for <see cref="SessionProjection.Build"/> (#12128).</summary>
    internal SessionProjectionCache ProjectionCache { get; } = new();

    /// <summary>Opt-in local specialist inference sidecar host (Sir, Osiris, Porter); disabled by default (#11887).</summary>
    public HelpersHost Helpers { get; internal set; } = HelpersHost.LoadFromDisk();

    /// <summary>Medium-confidence canonical command suggested by Sir awaiting player confirmation, or null.</summary>
    public string? PendingSirSuggestion { get; private set; }

    /// <summary>Calibrated confidence (0..1) of <see cref="PendingSirSuggestion"/>.</summary>
    public double? PendingSirConfidence { get; private set; }

    internal void ReplaceHelpers(HelpersHost host)
    {
        Helpers.Dispose();
        Helpers = host;
        PendingSirSuggestion = null;
        PendingSirConfidence = null;
    }

    public bool ConfigureHelpers(HelpersConfig next, bool persist = true)
    {
        Notes.Clear();
        List<string> errors = next.Validate();
        if (errors.Count > 0)
        {
            LastRefusal = string.Join(" ", errors);
            Notes.Add(LastRefusal);
            return false;
        }

        Helpers.ApplyConfig(next);
        PendingSirSuggestion = null;
        PendingSirConfidence = null;
        if (persist)
        {
            HelpersConfigStore.Save(next, Helpers.ConfigPath);
        }

        Notes.Add($"Helpers set to {HelpersConfig.FormatMode(next.ParsedMode)} (sir={(next.Sir.Enabled ? "on" : "off")}, osiris={(next.Osiris.Enabled ? "on" : "off")}, porter={(next.Porter.Enabled ? "on" : "off")}).");
        return true;
    }

    public void DisposeHelpers() => Helpers.Dispose();

    /// <summary>The bundle path/name of the open campaign (recorded in session logs for replay).</summary>
    public string? CampaignBundle { get; private set; }

    /// <summary>Refusal reason from the most recent command, or null when accepted.</summary>
    public string? LastRefusal { get; private set; }

    internal void ClearLastRefusal() => LastRefusal = null;

    internal void NoteRefusal(string? reason) => LastRefusal = reason;

    /// <summary>The module set of the open campaign.</summary>
    public ModuleSet? Set { get; private set; }

    public Definition? Campaign { get; private set; }

    /// <summary>
    /// The seed of the open campaign: character rolls use it with a scope per
    /// roll, and the game starts from it, so the session replays from it.
    /// </summary>
    public ulong Seed { get; private set; }

    /// <summary>The party being made, before play starts.</summary>
    public List<Character> Party { get; } = [];

    /// <summary>The player's ruleset-bound character stable, shared across campaigns.</summary>
    public List<StableEntry> Stable { get; } = [];

    private readonly Dictionary<Character, string> _stableLinks = new(ReferenceEqualityComparer.Instance);

    public string? StableIdOf(Character character) => _stableLinks.TryGetValue(character, out string? id) ? id : null;

    /// <summary>True when the open campaign says who the player starts as.</summary>
    public bool HasFixedStartingParty => Campaign is Definition campaign && PartyDomain.NamesStarters(campaign);

    public bool IsPartyFree => Campaign is Definition campaign && PartyDomain.SizeOf(campaign).Max == 0;

    /// <summary>True when the open campaign declares a module-owned <c>title_screen</c>.</summary>
    public bool HasTitleScreen => CampaignTitleScreen.HasTitleScreen(Campaign);

    /// <summary>Player-chosen values for <c>campaign.title_screen.new_game.options</c>, applied before <c>Runner.Begin</c>.</summary>
    public Dictionary<string, JsonNode?> NewGameOptionValues { get; } = new(StringComparer.Ordinal);

    /// <summary>Persisted index of recent save slots (newest first) for campaign-filtered Continue/Load menus.</summary>
    public List<SaveSlotSummary> SaveIndex { get; } = [];

    internal void RecordSaveSlot(SaveSlotSummary summary)
    {
        SaveIndex.RemoveAll(existing => string.Equals(existing.Slot, summary.Slot, StringComparison.OrdinalIgnoreCase));
        SaveIndex.Insert(0, summary);
        if (SaveIndex.Count > 32)
        {
            SaveIndex.RemoveRange(32, SaveIndex.Count - 32);
        }
    }

    internal void RestoreSaveSlot(SaveSlotSummary summary)
    {
        if (string.IsNullOrWhiteSpace(summary.Slot) || string.IsNullOrWhiteSpace(summary.CampaignId))
        {
            return;
        }

        if (!SaveIndex.Any(existing => string.Equals(existing.Slot, summary.Slot, StringComparison.OrdinalIgnoreCase)))
        {
            SaveIndex.Add(summary);
        }
    }

    /// <summary>
    /// The party member (from 0) whose inventory covers the view, or null.
    /// Presentation only: it is never saved, and leaving play closes it.
    /// </summary>
    public int? InventoryMember => Screen == Screen.Play && Runner is CampaignRunner runner && _inventoryMember < runner.State.Party.Count
        ? _inventoryMember
        : null;

    private int? _inventoryMember;

    /// <summary>
    /// Whether the player paused the clock. The running campaign keeps it
    /// (<see cref="CampaignRunner.Paused"/>), so the <c>pause</c> console command and
    /// the clock button agree; saves don't, and a new or loaded game runs.
    /// </summary>
    public bool ClockPaused => Runner?.Paused ?? false;

    /// <summary>Real-time player hit-confirm counter &amp; hitstop duration projected to viewmodel/reticle (#11882).</summary>
    public int RealtimeHitSeq { get; private set; }

    public int RealtimeHitStopMs { get; private set; }

    public bool RealtimeHitMarker { get; private set; }

    /// <summary>Whether the body the player plays began or ended part of an action, struck someone or was struck since this was last asked: the UI shows those at once.</summary>
    internal bool TakePlayerMoment()
    {
        bool had = _playerMoment;
        _playerMoment = false;
        return had;
    }

    private bool _playerMoment;

    private bool IsPlayersOwn(PlayFact fact)
    {
        (string Area, string? By, string? Struck)? of = fact switch
        {
            ActionPhaseFact phase => (phase.Area, phase.Body, null),
            ActionInterruptedFact cut => (cut.Area, cut.Body, null),
            ActionDoneFact done => (done.Area, done.Body, null),
            BodyHitFact hit => (hit.Area, hit.ByBody, hit.Struck),
            _ => null,
        };
        return of is var (area, by, struck)
            && Runner is CampaignRunner runner
            && TacticsArea.Find(runner.Rules, area)?.Party?.Id is string party
            && (by == party || struck == party);
    }

    /// <summary>Whether a presentation-only DOM modal overlay (game menu or character sheet) is open, which holds the clock without changing <see cref="ClockPaused"/>.</summary>
    public bool OverlayOpen { get; private set; }

    private readonly HostSteps _hostSteps = new();

    public void SetClockPaused(bool paused)
    {
        if (Runner is CampaignRunner runner)
        {
            runner.Paused = paused;
        }
    }

    public void SetOverlayOpen(bool open)
    {
        bool changed = OverlayOpen != open;
        OverlayOpen = open;
        if (changed)
        {
            QueueUiSound(open ? "menu_open" : "menu_close");
        }
    }

    /// <summary>The player's choices on the Engine's options menu; null where the session has no product around it, as in a test.</summary>
    internal PlayerChoices? Choices { get; set; }

    /// <summary>The vertical field of view the player chose, in degrees; null uses the area's or the campaign's own.</summary>
    public double? FieldOfViewOverride { get; set; }

    /// <summary>Player's override for verbose/diagnostic Journal logging; null uses campaign.journal.verbose (default false).</summary>
    public bool? VerboseJournalPicked { get; private set; }

    /// <summary>Whether low-level diagnostic movement pose, periodic calendar tick, and variable-change lines appear in the Journal.</summary>
    public bool VerboseJournal => VerboseJournalPicked ?? CampaignVerboseJournal;

    /// <summary>What the campaign asks of its journal, before the player chooses.</summary>
    public bool CampaignVerboseJournal =>
        Campaign is Definition campaign
        && campaign.Json.TryGetProperty("journal", out JsonElement journalEl)
        && journalEl.ValueKind == JsonValueKind.Object
        && journalEl.TryGetProperty("verbose", out JsonElement verboseEl)
        && verboseEl.ValueKind == JsonValueKind.True;

    public void SetVerboseJournal(bool? verbose)
    {
        Notes.Clear();
        VerboseJournalPicked = verbose;
        if (Runner is not null)
        {
            Runner.VerboseFeedbackOverride = verbose;
        }
    }

    /// <summary>Player's override for continuous 3D movement mode ("free" or "step"; null uses area/campaign default).</summary>
    public string? MovementModePicked { get; private set; }

    /// <summary>Resolved continuous 3D movement mode ("free" or "step").</summary>
    public string EffectiveMovementMode
    {
        get
        {
            if (Runner is CampaignRunner runner
                && ContinuousWorldDomain.Find(runner.State.Domains) is { MovementMode: string runtimeMode })
            {
                return runtimeMode;
            }

            if (MovementModePicked is string picked)
            {
                return picked;
            }

            if (Runner is CampaignRunner activeRunner)
            {
                return ContinuousAreaConfig.ResolveMovementMode(activeRunner.State.Area, activeRunner.State.Campaign);
            }

            if (Campaign is Definition campaign
                && campaign.Json.TryGetProperty("camera", out JsonElement cam)
                && cam.TryGetProperty("movement_mode", out JsonElement modeEl)
                && modeEl.ValueKind == JsonValueKind.String)
            {
                return modeEl.GetString()!;
            }

            return "free";
        }
    }

    public double EffectiveStepStride =>
        Runner is CampaignRunner runner
            ? ContinuousAreaConfig.ResolveStepStride(runner.State.Area, runner.State.Campaign)
            : 2.0;

    public double EffectiveTurnStepDegrees =>
        Runner is CampaignRunner runner
            ? ContinuousAreaConfig.ResolveTurnStepDegrees(runner.State.Area, runner.State.Campaign)
            : 22.5;

    public void SetMovementMode(string? mode)
    {
        Notes.Clear();
        if (mode is null || mode.Length == 0 || string.Equals(mode, "default", StringComparison.OrdinalIgnoreCase))
        {
            MovementModePicked = null;
            if (Runner is CampaignRunner clearRunner && ContinuousWorldDomain.Find(clearRunner.State.Domains) is { } cp)
            {
                cp.MovementMode = null;
            }

            return;
        }

        string norm = mode.Trim().ToLowerInvariant();
        if (norm is not ("free" or "step"))
        {
            Notes.Add($"'{mode}' is not a movement mode; use free or step.");
            return;
        }

        MovementModePicked = norm;
        if (Runner is CampaignRunner runner && ContinuousWorldDomain.Find(runner.State.Domains) is { } pose)
        {
            pose.MovementMode = norm;
        }
    }

    /// <summary>Resolved control menu customization (<c>campaign.controls</c>) for the active campaign.</summary>
    public ResolvedControlsConfig ResolvedControls() =>
        ModuleControlsReader.Read(Campaign);

    /// <summary>The player's values for declarative module options, keyed by <c>moduleId:optionId</c>.</summary>
    public Dictionary<string, JsonNode?> ModuleOptionValues { get; } = new(StringComparer.Ordinal);

    /// <summary>All declarative module options declared by the active module set and campaign.</summary>
    public IReadOnlyList<ResolvedModuleOption> ResolvedModuleOptions() =>
        ModuleOptionsReader.Collect(Set, Campaign);

    /// <summary>Returns the active value for a declared module option (player override or declared default).</summary>
    public Kernel.Expressions.Value CurrentOptionValue(ResolvedModuleOption entry)
    {
        if (ModuleOptionValues.TryGetValue(entry.QualifiedId, out JsonNode? stored) && stored is not null)
        {
            if (TryCoerceOptionValue(entry.Option, stored, out Kernel.Expressions.Value coerced))
            {
                return coerced;
            }
        }

        return entry.Option.Default;
    }

    /// <summary>Takes what the player chose on the options menu for a module option, null for its default, into play too.</summary>
    internal void TakeModuleOption(ResolvedModuleOption entry, Kernel.Expressions.Value? value, bool runCommand)
    {
        if (value is Kernel.Expressions.Value chosen)
        {
            ModuleOptionValues[entry.QualifiedId] = ValueToJsonNode(chosen);
        }
        else
        {
            ModuleOptionValues.Remove(entry.QualifiedId);
        }

        ApplyModuleOptionToRunner(entry, value ?? entry.Option.Default, runCommand);
    }

    /// <summary>Sets a declarative module option by qualified ID (or unqualified ID when unique), persists it, and syncs live game state.</summary>
    public bool SetModuleOption(string id, JsonElement rawValue)
    {
        Notes.Clear();
        IReadOnlyList<ResolvedModuleOption> declared = ResolvedModuleOptions();
        ResolvedModuleOption? match = declared.FirstOrDefault(o => string.Equals(o.QualifiedId, id, StringComparison.OrdinalIgnoreCase))
            ?? declared.FirstOrDefault(o => string.Equals(o.Option.Id, id, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            Notes.Add($"'{id}' is not a declared module option.");
            return false;
        }

        JsonNode? node = JsonNode.Parse(rawValue.GetRawText());
        if (node is null || !TryCoerceOptionValue(match.Option, node, out Kernel.Expressions.Value typed))
        {
            Notes.Add($"Value '{rawValue.GetRawText()}' is not valid for option '{match.Option.Label}'.");
            return false;
        }

        ModuleOptionValues[match.QualifiedId] = ValueToJsonNode(typed);
        ApplyModuleOptionToRunner(match, typed, runCommand: true);
        return true;
    }

    /// <summary>Applies the player's module options and movement mode onto the active runner, those of a campaign opened just now too.</summary>
    internal void ApplyAllModuleOptions()
    {
        Choices?.Follow();
        if (Runner is not CampaignRunner runner)
        {
            return;
        }

        if (MovementModePicked is string pickedMode && ContinuousWorldDomain.Find(runner.State.Domains) is { } pose)
        {
            pose.MovementMode = pickedMode;
        }

        foreach (ResolvedModuleOption entry in ResolvedModuleOptions())
        {
            Kernel.Expressions.Value value = CurrentOptionValue(entry);
            ApplyModuleOptionToRunner(entry, value, runCommand: false);
        }
    }

    private void ApplyModuleOptionToRunner(ResolvedModuleOption entry, Kernel.Expressions.Value value, bool runCommand)
    {
        if (Runner is not CampaignRunner runner)
        {
            return;
        }

        if (entry.Option.ScriptState is string fieldName)
        {
            RustyTales.Sdk.Scripts.ScriptState scripts = runner.State.Domains.Get(RustyTales.Sdk.Scripts.ScriptsSection.Instance);
            scripts.Of(entry.ModuleId).Fields[fieldName] = RustyTales.Kernel.Scripts.ScriptSchema.FromScalar(value);
        }

        if (entry.Option.Variable is string varId)
        {
            runner.State.Variables[varId] = value;
        }

        if (runCommand && entry.Option.Command is string cmdTemplate && Screen == Screen.Play)
        {
            string formattedVal = value.Type switch
            {
                Kernel.Expressions.ExprType.Boolean => value.Boolean ? "true" : "false",
                Kernel.Expressions.ExprType.Number => value.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => value.Text,
            };
            string cmd = cmdTemplate.Contains("{value}", StringComparison.Ordinal)
                ? cmdTemplate.Replace("{value}", formattedVal, StringComparison.Ordinal)
                : $"{cmdTemplate} {formattedVal}";
            try
            {
                List<PlayFact> facts = runner.Execute(cmd, DeterministicRandom.Shared);
                if (facts.Count > 0)
                {
                    Record(null, facts);
                }
            }
            catch (RuleFailure failure)
            {
                Notes.Add(Describe(failure.Diagnostic));
            }
        }
    }

    internal static JsonNode ValueToJsonNode(Kernel.Expressions.Value value) => value.Type switch
    {
        Kernel.Expressions.ExprType.Boolean => JsonValue.Create(value.Boolean)!,
        Kernel.Expressions.ExprType.Number => JsonValue.Create(value.Number)!,
        _ => JsonValue.Create(value.Text)!,
    };

    private static bool TryCoerceOptionValue(Kernel.Modules.ModuleOption opt, JsonNode node, out Kernel.Expressions.Value value)
    {
        value = default;
        if (opt.Kind == Kernel.Modules.ModuleOption.ToggleKind)
        {
            if (node is JsonValue jv && jv.TryGetValue(out bool b))
            {
                value = Kernel.Expressions.Value.Of(b);
                return true;
            }

            if (node is JsonValue jvs && jvs.TryGetValue(out string? s))
            {
                if (s is "true" or "on" or "1")
                {
                    value = Kernel.Expressions.Value.Of(true);
                    return true;
                }

                if (s is "false" or "off" or "0")
                {
                    value = Kernel.Expressions.Value.Of(false);
                    return true;
                }
            }

            return false;
        }

        if (opt.Kind == Kernel.Modules.ModuleOption.SelectKind)
        {
            if (node is JsonValue jv && jv.TryGetValue(out string? s)
                && opt.Choices is not null && opt.Choices.Any(c => c.Value == s))
            {
                value = Kernel.Expressions.Value.Of(s);
                return true;
            }

            return false;
        }

        if (opt.Kind == Kernel.Modules.ModuleOption.RangeKind)
        {
            decimal num;
            if (node is JsonValue jv && jv.TryGetValue(out decimal dec))
            {
                num = dec;
            }
            else if (node is JsonValue jvd && jvd.TryGetValue(out double dbl))
            {
                num = (decimal)dbl;
            }
            else if (node is JsonValue jvs && jvs.TryGetValue(out string? s)
                && decimal.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal parsed))
            {
                num = parsed;
            }
            else
            {
                return false;
            }

            double d = (double)num;
            if (opt.Min is double min && d < min)
            {
                num = (decimal)min;
            }

            if (opt.Max is double max && d > max)
            {
                num = (decimal)max;
            }

            value = Kernel.Expressions.Value.Of(num);
            return true;
        }

        return false;
    }

    public void ToggleClockPaused() => SetClockPaused(!ClockPaused);

    /// <summary>Whether the Engine is preparing shaders/resources behind the area-load cover for a newly entered scene.</summary>
    public bool ScenePreparing { get; internal set; }

    /// <summary>
    /// Whether the Engine's gameplay time should hold: determined solely by the
    /// centralized campaign clock (<see cref="CampaignRunner.GetClockStatus"/>)
    /// when play is in a real-time or stepped area (incorporating pause, Superhot active-time
    /// gating, stepped idle gating, domain holds, campaign end, awaiting input, and presentation overlays).
    /// World audio, tweens, particles, and voxel flows then hold with the simulation and
    /// advance by bounded Engine steps whenever discrete commands advance the campaign clock (#13039).
    /// </summary>
    public bool HoldsWorld =>
        Screen == Screen.Play
        && Runner is CampaignRunner runner
        && runner.GetClockStatus(externalHold: OverlayOpen || InventoryMember is not null || ScenePreparing) is ClockStatus clockStatus
        && ((clockStatus.IsRealTime && clockStatus.Holding)
            || (clockStatus.IsStepped && (clockStatus.Holding || !runner.StillPassing)));

    private (CampaignRunner? Runner, Definition? Area) _engineTimeScope;
    private long _engineSyncedElapsedMs;
    private double _engineDebtSeconds;
    private bool _worldHeld;

    /// <summary>
    /// Accumulates any discrete campaign-clock seconds run outside live Engine-admitted ticks
    /// (for example Superhot discrete actions, stepped commands, or <c>wait</c>) for the active area,
    /// resetting the baseline on runner or area change.
    /// </summary>
    private void CollectDiscreteEngineDebt()
    {
        if (Guest || Screen != Screen.Play || Runner is not CampaignRunner runner)
        {
            _engineTimeScope = default;
            _engineSyncedElapsedMs = 0;
            _engineDebtSeconds = 0.0;
            return;
        }

        (CampaignRunner Runner, Definition Area) current = (runner, runner.State.Area);
        if (current != _engineTimeScope)
        {
            _engineTimeScope = current;
            _engineSyncedElapsedMs = runner.State.Clock.ElapsedMs;
            _engineDebtSeconds = 0.0;
            return;
        }

        long elapsed = runner.State.Clock.ElapsedMs;
        long deltaMs = elapsed - _engineSyncedElapsedMs;
        if (deltaMs > 0 && runner.EvaluateClock().RunsClock)
        {
            _engineDebtSeconds += deltaMs / 1000.0;
        }

        _engineSyncedElapsedMs = elapsed;
    }

    /// <summary>
    /// Keeps the Engine's <see cref="IGameplayTimeService"/> synchronized with the campaign clock:
    /// runs realtime when live, holds when paused/Superhot-idle/stepped-idle, and requests a bounded
    /// <see cref="GameplayTimeConvenience.Advance"/> whenever discrete commands advance the campaign
    /// clock while the world is held so Engine fire/smoke/water workers and <c>VoxelAreaRenderer.Step</c>
    /// stay in sync with <c>Clock.ElapsedMs</c> — preserving any outstanding discrete simulation debt
    /// if live input interrupts a bounded advance (#13039).
    /// </summary>
    internal void SyncGameplayTime(IEngineContext engine, double stepSeconds)
    {
        bool hold = HoldsWorld;
        if (ScenePreparing)
        {
            // Keep baseline and discrete debt intact across scene preparation so discrete commands
            // issued while preparing still play once the cover lifts.
            CollectDiscreteEngineDebt();

            if (!_worldHeld)
            {
                _worldHeld = true;
                engine.GameplayTime.Hold();
            }

            return;
        }

        CollectDiscreteEngineDebt();
        if (!hold)
        {
            if (_worldHeld)
            {
                _worldHeld = false;
                engine.GameplayTime.RunRealtime();
            }
            else
            {
                GameplayTimeReadout current = engine.GameplayTime.Read();
                if (current.Held || current.AdvanceRemainingSteps > 0)
                {
                    engine.GameplayTime.RunRealtime();
                }
            }

            return;
        }

        GameplayTimeReadout readout = engine.GameplayTime.Read();
        double effectiveStep = readout.FixedStepHz > 0
            ? 1.0 / readout.FixedStepHz
            : (stepSeconds > 0 ? stepSeconds : 1.0 / 60.0);
        double remainingSeconds = readout.AdvanceRemainingSteps * effectiveStep;
        if (_engineDebtSeconds > 0.0005)
        {
            if (readout.AdvanceRemainingSteps == 0 || _engineDebtSeconds > remainingSeconds + (effectiveStep * 0.5))
            {
                _worldHeld = false;
                engine.GameplayTime.Advance(_engineDebtSeconds, GameplayTimeConvenience.RealtimeRate);
            }
            else
            {
                // Active bounded advance already covers outstanding debt; let it drain without jitter.
                _worldHeld = false;
            }

            return;
        }

        if (readout.AdvanceRemainingSteps > 0)
        {
            // Let an active bounded advance finish admitting its remaining steps; the Engine holds automatically at 0.
            _worldHeld = false;
            return;
        }

        if (!_worldHeld || !readout.Held)
        {
            _worldHeld = true;
            engine.GameplayTime.Hold();
        }
    }

    /// <summary>
    /// One Engine update's time and hosting, after its input: runs the clock on
    /// the admitted steps, then takes the hosted session's events and shares the
    /// host's view. In a real-time area the saved game moves every clock step, so
    /// the view goes to guests only on an update that changed something
    /// (<paramref name="changed"/>, the clock, or a guest's message). Returns
    /// whether anything shown changed.
    /// </summary>
    public bool Update(IEngineContext engine, uint admittedSteps, double stepSeconds, bool changed)
    {
        long? before = Runner?.Step;
        changed |= AdvanceClock(engine, admittedSteps, stepSeconds, out bool liveStepsConsumed);
        if (admittedSteps > 0
            && !liveStepsConsumed
            && !Guest
            && Screen == Screen.Play
            && Runner is CampaignRunner heldRunner
            && !ScenePreparing
            && heldRunner.EvaluateClock().RunsClock)
        {
            CollectDiscreteEngineDebt();
            _engineDebtSeconds = Math.Max(0.0, _engineDebtSeconds - (admittedSteps * stepSeconds));
        }

        SteppedClock = before is not null && Runner?.Step != before;
        _shown = (Runner, Runner?.State.Area);
        changed |= Hosting.Tick(engine, shareView: changed || !RunsRealTime);
        return changed;
    }

    /// <summary>The game and the area that the last update ended in: whatever is shown is shown at the end of an update.</summary>
    private (CampaignRunner? Runner, Definition? Area) _shown;

    /// <summary>
    /// Whether the smoke and water of <paramref name="runner"/>'s area are still to come: it was loaded or entered in this
    /// update, or the cover waits for them. Until then all is clear and dry there, so no time passes (#12657).
    /// </summary>
    private bool AwaitsFlows(CampaignRunner runner) =>
        AreaFlows.Of(runner.State.Area) is not null && (ScenePreparing || _shown != (runner, runner.State.Area));

    /// <summary>Whether the last update ran a step of the campaign clock, where a fight's work is done.</summary>
    internal bool SteppedClock { get; private set; }

    /// <summary>Whether play is in a real-time area, where the clock runs between commands.</summary>
    public bool RunsRealTime => Screen == Screen.Play && Runner is CampaignRunner runner && runner.EvaluateClock().IsRealTime;

    /// <summary>
    /// Advances the campaign clock by the Engine's admitted steps
    /// (<paramref name="admittedSteps"/> × <paramref name="stepSeconds"/>), carrying
    /// what's under a millisecond to the next update. Returns whether the steps
    /// changed what the player sees: they reported facts. A step that
    /// reported none publishes nothing, so a quiet real-time area costs no
    /// projection, publish or hosted view. Only a real-time area's time runs
    /// on its own: a stepped area's clock runs after the party's commands.
    /// </summary>
    public bool AdvanceClock(IEngineContext engine, uint admittedSteps, double stepSeconds) =>
        AdvanceClock(engine, admittedSteps, stepSeconds, out _);

    private bool AdvanceClock(IEngineContext engine, uint admittedSteps, double stepSeconds, out bool liveStepsConsumed)
    {
        liveStepsConsumed = false;
        if (Guest || Runner is not CampaignRunner runner)
        {
            return false;
        }

        if (AwaitsFlows(runner))
        {
            return false;
        }

        if (runner.StillPassing)
        {
            return PassClock(engine, runner, () => runner.ContinuePassing(DeterministicRandom.Shared));
        }

        if (!RunsRealTime || HoldsWorld)
        {
            return false;
        }

        int ms = _hostSteps.Milliseconds(admittedSteps, stepSeconds);
        if (ms == 0)
        {
            return false;
        }

        liveStepsConsumed = true;
        CollectDiscreteEngineDebt();
        long before = runner.Step;
        return PassClock(engine, runner, () =>
        {
            List<PlayFact> facts = runner.Advance(ms, DeterministicRandom.Shared, () => AwaitsFlows(runner), out long ranMs);
            if (_engineTimeScope == (runner, runner.State.Area))
            {
                _engineSyncedElapsedMs = runner.State.Clock.ElapsedMs;
                if (ms > ranMs)
                {
                    _engineDebtSeconds = Math.Max(0.0, _engineDebtSeconds - ((ms - ranMs) / 1000.0));
                }
            }
            else
            {
                _engineTimeScope = (runner, runner.State.Area);
                _engineSyncedElapsedMs = runner.State.Clock.ElapsedMs;
                _engineDebtSeconds = 0.0;
            }

            Recorder.AddClockTime(ranMs, before);
            return facts;
        });
    }

    /// <summary>
    /// Passes the rest of a wait or journey that paused for too much work, for a caller that reports on the
    /// finished command and draws nothing meanwhile (live debug).
    /// </summary>
    public void FinishPassing(IEngineContext engine)
    {
        while (!Guest && Runner is { StillPassing: true } runner)
        {
            PassClock(engine, runner, () => runner.ContinuePassing(DeterministicRandom.Shared));
        }
    }

    /// <summary>Passes time outside any command and shows what came of it; returns whether that changed what the player sees.</summary>
    private bool PassClock(IEngineContext engine, CampaignRunner runner, Func<List<PlayFact>> pass)
    {
        int answered = runner.InterruptionsAnswered;
        long visualBefore = TacticsDomain.StateOf(runner.State.Domains).VisualVersion;
        try
        {
            LastRefusal = null;
            List<PlayFact> facts = pass();
            if (runner.InterruptionsAnswered != answered)
            {
                // A replayed wait stops where something asked for the player, so the time after it is another wait.
                Recorder.Flush(this);
            }

            long visualAfter = TacticsDomain.StateOf(runner.State.Domains).VisualVersion;
            bool visualChanged = visualAfter != visualBefore;
            bool onlyBodyMotion = facts.Count == 0
                || facts.All(f => f is BodyMotionFact or BodyArrivedFact or BodyCancelledFact or BodyBlockedFact);
            if (onlyBodyMotion)
            {
                ProjectionCache.NoteQuietClockStep(runner.State.Clock.Step, runner.State.Clock.PresentMs);
            }
            else
            {
                ProjectionCache.NoteGameplayClockStep();
            }

            if (facts.Count == 0 && !visualChanged)
            {
                return false;
            }

            if (facts.Count > 0)
            {
                Record(null, facts);
                SyncCombat(engine);
            }

            return true;
        }
        catch (RuleFailure failure)
        {
            LastRefusal = Describe(failure.Diagnostic);
            Notes.Add(LastRefusal);
            return true;
        }
    }

    /// <summary>Opens the inventory on a party member, or closes it with null.</summary>
    public void ShowInventory(int? member)
    {
        int? previous = _inventoryMember;
        _inventoryMember = Screen == Screen.Play && Runner is CampaignRunner runner && member is int index && index >= 0 && index < runner.State.Party.Count
            ? index
            : null;
        if (previous is null && _inventoryMember is not null)
        {
            QueueUiSound("menu_open");
        }
        else if (previous is not null && _inventoryMember is null)
        {
            QueueUiSound("menu_close");
        }
        else if (previous is not null && _inventoryMember is not null && previous != _inventoryMember)
        {
            QueueUiSound("page_turn");
        }
    }

    /// <summary>Optional dev-console override for combat framing ("tactical", "first_person" or "side_view").</summary>
    public string? CombatPresentationOverride { get; set; }

    /// <summary>Local CLI Workbench URL used by the optional in-game debug surface.</summary>
    public string WorkbenchUrl { get; set; } = Environment.GetEnvironmentVariable("TALES_WORKBENCH_URL") is { Length: > 0 } envUrl
        ? envUrl.TrimEnd('/')
        : "http://127.0.0.1:4173";

    /// <summary>Resolved combat presentation mode: dev override, else campaign override, else combat definition, else tactical.</summary>
    public string CombatPresentation(Definition? combat)
    {
        if (CombatPresentationOverride is string forced)
        {
            return forced;
        }

        if (Campaign is Definition campaign && campaign.Json.TryGetProperty("combat_presentation", out JsonElement fromCampaign) && fromCampaign.GetString() is string campaignMode)
        {
            return campaignMode;
        }

        if (combat is not null && combat.Json.TryGetProperty("presentation", out JsonElement fromCombat) && fromCombat.GetString() is string combatMode)
        {
            return combatMode;
        }

        return "tactical";
    }

    internal sealed record QueuedSound(
        Definition Sound,
        ModuleSet SourceSet,
        AudioBus? BusOverride = null,
        float VolumeScale = 1f,
        float PitchScale = 1f,
        System.Numerics.Vector3? WorldPos = null,
        float SpatialRange = 12f);

    private readonly List<QueuedSound> _sounds = [];
    private readonly WadingSteps _wading = new();

    /// <summary>The facts the scene shows as motion and choreography (timed moves, action phases), until it takes them.</summary>
    private readonly List<PlayFact> _sceneFacts = [];

    public CampaignRunner? Runner
    {
        get;
        private set
        {
            field = value;
            if (value is not null)
            {
                value.WorkPerTurn = ScheduledWorkPerUpdate;
            }
        }
    }

    /// <summary>
    /// How much scheduled work one update runs before the rest of a long wait or journey is left for the next,
    /// so that a busy distant world never holds up drawing. The result is the same however it is split.
    /// </summary>
    private const int ScheduledWorkPerUpdate = 64;

    /// <summary>
    /// The rules play reads: the running campaign's (the module set's plus the
    /// areas it has generated), or the module set's when no campaign runs.
    /// </summary>
    public RuleSet? Rules => Runner?.Rules ?? Set?.Rules;

    /// <summary>The combat on the combat screen: the live fight, or the one that just finished.</summary>
    // Finishing a fight clears Core's pending state. Keep the finished fight's
    // last observation on screen, with its stable IDs and resources, until
    // Continue is pressed.
    public CombatObservation? Combat => _completedCombat ?? Runner?.Fights.Current;

    /// <summary>The metadata captured at the live combat boundary, including after a terminal command.</summary>
    public PendingCombatState? CombatMetadata => Runner?.State.PendingCombat ?? _completedCombatMetadata;

    /// <summary>A fight that has just finished and is still on the combat screen, until Continue.</summary>
    public PendingCombatState? FinishedFight => _completedCombat is null ? null : _completedCombatMetadata;

    /// <summary>
    /// True for a multiplayer guest: its screen comes from the host's views
    /// (<see cref="ShowView"/>) and its commands go to the host instead of
    /// running here.
    /// </summary>
    public bool Guest { get; private set; }

    /// <summary>
    /// Who plays what when this game is hosted, or null for single-player.
    /// A guest keeps the host's copy, from its views, only to show it.
    /// </summary>
    public PartyTable? Table { get; set; }

    /// <summary>This player's Engine session member (the host is 1).</summary>
    public uint LocalMember { get; set; } = PartyTable.HostMember;

    /// <summary>
    /// A player left the hosted table: their seat waits for a rejoin, the
    /// lead returns to the host if they held it, and their characters fight
    /// under Core's automatic control meanwhile, mid-fight included.
    /// </summary>
    public void SeatLeft(IEngineContext engine, uint member)
    {
        if (Table is not PartyTable table || table.SeatOf(member) is not Seat seat)
        {
            return;
        }

        table.Leave(member);
        foreach (int index in seat.Characters)
        {
            if (Control(engine, index, CombatControlMode.Automatic))
            {
                table.Covered.Add(index);
            }
        }
    }

    /// <summary>A player joined, or rejoined with the same key and gets back their seat and the characters covered for them.</summary>
    public Seat? SeatJoined(IEngineContext engine, uint member, string key, string name)
    {
        if (Table is not PartyTable table)
        {
            return null;
        }

        Seat seat = table.Join(member, key, name);
        foreach (int index in seat.Characters.Where(table.Covered.Remove).ToList())
        {
            Control(engine, index, CombatControlMode.Manual);
        }

        return seat;
    }

    /// <summary>Sets a party member's combat control preference and live combat controller (when fighting).</summary>
    public bool SetMemberCombatMode(IEngineContext engine, int index, CombatControlMode mode) => Control(engine, index, mode, out _);

    /// <summary>Sets a party member's combat control preference and reports the live combatant ID updated, if any.</summary>
    internal bool SetMemberCombatMode(IEngineContext engine, int index, CombatControlMode mode, out string? liveActorId) =>
        Control(engine, index, mode, out liveActorId);

    /// <summary>Sets a party member's controller: in a live fight through Core, and as their preference for fights to come.</summary>
    private bool Control(IEngineContext engine, int index, CombatControlMode mode) => Control(engine, index, mode, out _);

    private bool Control(IEngineContext engine, int index, CombatControlMode mode, out string? liveActorId)
    {
        liveActorId = null;
        if (Runner?.State.Party is not IReadOnlyList<Character> party || index < 0 || index >= party.Count)
        {
            return false;
        }

        party[index].CombatControlPreference = mode;
        if (Runner.State.PendingCombat?.Participants.FirstOrDefault(participant => participant.Id == party[index].Id) is PendingCombatantSource fighter)
        {
            liveActorId = fighter.Id;
            SetCombatController(engine, fighter.Id, mode);
        }

        return true;
    }

    /// <summary>A guest's commands waiting to be sent to the host, oldest first.</summary>
    public List<JsonElement> Outbox { get; } = [];

    /// <summary>The seats saved beside the last loaded save, for hosting it again; null when it was saved alone.</summary>
    public PartyTable? SavedSeats { get; private set; }

    /// <summary>
    /// The table for hosting this game: the loaded save's seats when it had
    /// them, with each absent player's characters on automatic control until
    /// they rejoin; else an empty table.
    /// </summary>
    public PartyTable NewTable(IEngineContext engine)
    {
        Table = SavedSeats ?? new PartyTable();
        SavedSeats = null;
        foreach (Seat seat in Table.Seats)
        {
            foreach (int index in seat.Characters)
            {
                if (Control(engine, index, CombatControlMode.Automatic))
                {
                    Table.Covered.Add(index);
                }
            }
        }

        return Table;
    }

    /// <summary>
    /// Attaches (or rejoins) a local external-agent seat on <see cref="Table"/>
    /// without starting an Engine P2P session, optionally claiming party indices.
    /// </summary>
    public Seat? ExternalSeatJoin(IEngineContext engine, string rawName, IReadOnlyList<int>? claimIndices, out string? error)
    {
        error = ValidateSeatName(rawName, out string name);
        if (error is not null)
        {
            return null;
        }

        if (Guest)
        {
            error = "External seats attach to the host game, not a guest view.";
            return null;
        }

        PartyTable table = Table ?? EnsureSoloTable(engine);
        string key = $"{Seat.ExternalKeyPrefix}{name.ToLowerInvariant()}";
        Seat? existing = table.Seats.FirstOrDefault(seat => string.Equals(seat.Key, key, StringComparison.Ordinal));
        uint memberId = existing is { Member: >= PartyTable.ExternalMemberStart }
            ? existing.Member
            : NextExternalMemberId(table);

        Seat seat = SeatJoined(engine, memberId, key, name)!;
        seat.Name = name;

        if (claimIndices is not null)
        {
            error = ApplyExternalClaims(engine, table, seat, claimIndices);
            if (error is not null)
            {
                return null;
            }
        }

        return seat;
    }

    /// <summary>Replaces the party indices owned by an attached external-agent seat.</summary>
    public Seat? ExternalSeatClaim(IEngineContext engine, string rawName, IReadOnlyList<int> claimIndices, out string? error)
    {
        error = null;
        if (FindExternalSeat(rawName) is not Seat seat || Table is not PartyTable table)
        {
            error = $"No external seat named '{rawName}' is registered.";
            return null;
        }

        error = ApplyExternalClaims(engine, table, seat, claimIndices);
        return error is null ? seat : null;
    }

    /// <summary>
    /// Detaches an external-agent seat: keeps its seat for rejoin and immediately
    /// hands its owned characters back to Core automatic combat control so play never stalls.
    /// </summary>
    public Seat? ExternalSeatLeave(IEngineContext engine, string rawName, out string? error)
    {
        error = null;
        if (FindExternalSeat(rawName) is not Seat seat)
        {
            error = $"No external seat named '{rawName}' is registered.";
            return null;
        }

        SeatLeft(engine, seat.Member);
        return seat;
    }

    /// <summary>
    /// Detaches and removes an external-agent seat permanently, clearing the solo
    /// table when no hosted session or other external seats remain.
    /// </summary>
    public bool ExternalSeatRemove(IEngineContext engine, string rawName, out string? error)
    {
        error = null;
        if (FindExternalSeat(rawName) is not Seat seat || Table is not PartyTable table)
        {
            error = $"No external seat named '{rawName}' is registered.";
            return false;
        }

        List<int> owned = [.. seat.Characters];
        SeatLeft(engine, seat.Member);
        table.Seats.Remove(seat);
        foreach (int index in owned)
        {
            table.Covered.Remove(index);
            Control(engine, index, CombatControlMode.Manual);
        }

        if (!Hosting.Active && table.Seats.All(other => other.Member == PartyTable.HostMember))
        {
            Table = null;
            LocalMember = PartyTable.HostMember;
        }

        return true;
    }

    /// <summary>Passes party leadership to an attached external seat by name, or back to <c>host</c>.</summary>
    public string? ExternalSeatPassLead(string rawTarget, out Seat? leader)
    {
        leader = null;
        if (Table is not PartyTable table)
        {
            return "No table is active. Join an external seat first.";
        }

        string trimmed = (rawTarget ?? "").Trim();
        Seat? target = string.Equals(trimmed, "host", StringComparison.OrdinalIgnoreCase)
            ? table.SeatOf(PartyTable.HostMember)
            : table.Seats.FirstOrDefault(seat =>
                string.Equals(seat.Name, trimmed, StringComparison.OrdinalIgnoreCase)
                || (seat.External && string.Equals(seat.Key, $"{Seat.ExternalKeyPrefix}{trimmed.ToLowerInvariant()}", StringComparison.Ordinal)));
        if (target is null)
        {
            return $"No seated player matches '{rawTarget}'.";
        }

        if (table.PassLead(target.Member) is string problem)
        {
            return problem;
        }

        leader = target;
        return null;
    }

    public Seat? FindExternalSeat(string rawName)
    {
        if (Table is not PartyTable table || string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        string trimmed = rawName.Trim();
        string key = $"{Seat.ExternalKeyPrefix}{trimmed.ToLowerInvariant()}";
        return table.Seats.FirstOrDefault(seat =>
            seat.External
            && (string.Equals(seat.Name, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(seat.Key, key, StringComparison.Ordinal)));
    }

    private PartyTable EnsureSoloTable(IEngineContext engine)
    {
        PartyTable table = NewTable(engine);
        LocalMember = PartyTable.HostMember;
        if (table.SeatOf(PartyTable.HostMember) is null)
        {
            table.Join(PartyTable.HostMember, "local-host", "Host");
        }

        // Explicitly claim unclaimed party members for Host so passing lead to an
        // external sherpa leaves the human's own characters under human control.
        int partyCount = Screen == Screen.Party ? Party.Count : Runner?.State.Party.Count ?? 0;
        for (int index = 0; index < partyCount; index++)
        {
            if (!table.Seats.Any(existing => existing.Characters.Contains(index)))
            {
                table.Claim(PartyTable.HostMember, index);
            }
        }

        return table;
    }

    private static uint NextExternalMemberId(PartyTable table)
    {
        uint max = PartyTable.ExternalMemberStart - 1;
        foreach (Seat seat in table.Seats)
        {
            if (seat.Member > max)
            {
                max = seat.Member;
            }
        }

        return max + 1;
    }

    private string? ApplyExternalClaims(IEngineContext engine, PartyTable table, Seat seat, IReadOnlyList<int> claimIndices)
    {
        int partyCount = Screen == Screen.Party ? Party.Count : Runner?.State.Party.Count ?? 0;
        foreach (int index in claimIndices)
        {
            if (index < 0 || index >= partyCount)
            {
                return partyCount == 0
                    ? "Start a campaign or roll a party before claiming party members."
                    : $"Party member {index + 1} is out of range (1..{partyCount}).";
            }
        }

        foreach (int oldIndex in seat.Characters.ToList())
        {
            seat.Characters.Remove(oldIndex);
            if (table.Covered.Remove(oldIndex))
            {
                Control(engine, oldIndex, CombatControlMode.Manual);
            }

            if (!Hosting.Active && !table.Seats.Any(other => other.Characters.Contains(oldIndex)))
            {
                table.Claim(PartyTable.HostMember, oldIndex);
            }
        }

        foreach (int index in claimIndices.Distinct())
        {
            table.Claim(seat.Member, index);
            if (seat.Connected)
            {
                table.Covered.Remove(index);
                Control(engine, index, CombatControlMode.Manual);
            }
            else if (Control(engine, index, CombatControlMode.Automatic))
            {
                table.Covered.Add(index);
            }
        }

        return null;
    }

    private static string? ValidateSeatName(string rawName, out string normalized)
    {
        normalized = (rawName ?? "").Trim();
        if (normalized.Length is 0 or > 24
            || !normalized.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
        {
            return "Seat name must use 1–24 letters, digits, '-' or '_'.";
        }

        return null;
    }

    /// <summary>Hosting or joining a game over the Engine session service.</summary>
    public HostedGame Hosting => _hosting ??= new HostedGame(this);

    private HostedGame? _hosting;

    /// <summary>The campaign module a host's view needs that this guest lacks, or null.</summary>
    public (string Id, string Version)? Missing { get; private set; }

    /// <summary>A guest's game ended or was left: back to the title screen, playing alone again.</summary>
    public void LeaveAsGuest()
    {
        Guest = false;
        Missing = null;
        Outbox.Clear();
        Quit();
    }

    /// <summary>The play transcript's latest lines, oldest first.</summary>
    public List<string> Log { get; } = [];

    /// <summary>Queues a named UI sound cue from the active skin (<c>skin.sounds.&lt;cue&gt;</c>).</summary>
    public void QueueUiSound(string cue)
    {
        if (ActiveSkin is not var (skinSet, skin) || skinSet.Rules is not RuleSet skinRules)
        {
            return;
        }

        if (skinRules.TryReference(skin, $"$.sounds.{cue}") is Definition sound)
        {
            _sounds.Add(new QueuedSound(sound, skinSet, AudioBus.Ui));
        }
    }

    /// <summary>Queues a presentation-only combat/prop SFX clip or sound bank on the Sfx bus.</summary>
    internal void EnqueueSfx(ModuleSet set, Definition sound) => _sounds.Add(new QueuedSound(sound, set, AudioBus.Sfx));

    /// <summary>The sounds play brought since the last call, in order, to be played once each.</summary>
    internal List<QueuedSound> TakeSounds()
    {
        List<QueuedSound> sounds = [.. _sounds];
        _sounds.Clear();
        return sounds;
    }

    /// <summary>The timed moves and action phases play reported since the last call, in order, for the scene to show once each.</summary>
    internal List<PlayFact> TakeSceneFacts()
    {
        List<PlayFact> facts = [.. _sceneFacts];
        _sceneFacts.Clear();
        return facts;
    }

    private Definition? _pendingVideo;
    private bool _skipVideoRequested;
    private bool _stopVideoRequested;
    private int _vignetteNextRequested;
    private bool _vignetteSkipRequested;

    /// <summary>Live playback state of the currently active vignette (synced by <c>SceneView</c>).</summary>
    public LiveVignetteState? ActiveVignette { get; internal set; }

    /// <summary>The latest cutscene video asset play triggered since the last call, or null.</summary>
    public Definition? TakeVideo()
    {
        Definition? video = _pendingVideo;
        _pendingVideo = null;
        return video;
    }

    /// <summary>Queues a skip request for any active Engine cutscene video.</summary>
    public void RequestSkipVideo()
    {
        _skipVideoRequested = true;
    }

    /// <summary>Whether the player requested skipping the active video since the last call.</summary>
    public bool TakeSkipVideoRequested()
    {
        bool requested = _skipVideoRequested;
        _skipVideoRequested = false;
        return requested;
    }

    /// <summary>Whether a picture clear or non-video picture replacement requested stopping any active video since the last call.</summary>
    public bool TakeStopVideoRequested()
    {
        bool requested = _stopVideoRequested;
        _stopVideoRequested = false;
        return requested;
    }

    /// <summary>Queues a manual advance to the next beat on an active timed vignette.</summary>
    public void RequestVignetteNext()
    {
        _vignetteNextRequested++;
    }

    /// <summary>Queues a skip request on an active timed vignette (honoring per-beat <c>skippable</c>).</summary>
    public void RequestVignetteSkip()
    {
        _vignetteSkipRequested = true;
    }

    /// <summary>Consumes one queued manual vignette beat advance request.</summary>
    internal bool TakeVignetteNextRequested()
    {
        if (_vignetteNextRequested <= 0)
        {
            return false;
        }

        _vignetteNextRequested--;
        return true;
    }

    /// <summary>Consumes a queued vignette skip request.</summary>
    internal bool TakeVignetteSkipRequested()
    {
        bool requested = _vignetteSkipRequested;
        _vignetteSkipRequested = false;
        return requested;
    }

    /// <summary>What the last command produced that isn't play: problems and confirmations.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>The skins the player may pick from.</summary>
    public List<SkinChoice> Skins { get; private set; } = [];

    /// <summary>The skin the player picked, with the module set it was loaded from; null for the campaign's own (or none).</summary>
    public (SkinChoice Choice, ModuleSet Set, Definition Skin)? PickedSkin { get; private set; }

    /// <summary>The skin the panels wear: the player's pick, else the open campaign's, else none.</summary>
    public (ModuleSet Set, Definition Skin)? ActiveSkin =>
        PickedSkin is var (_, set, skin) ? (set, skin)
        : Set?.Rules is RuleSet rules && Campaign is Definition campaign && campaign.Json.TryGetProperty("skin", out _) ? (Set, rules.Reference(campaign, "$.skin"))
        : null;

    /// <summary>The player's own layout proportions, by part name; null for the skin's (or the Game's) own.</summary>
    public Dictionary<string, double>? LayoutPicked { get; private set; }

    /// <summary>The proportions the panels use: the Game's defaults, then the active skin's, then the player's.</summary>
    public Dictionary<string, double> Layout
    {
        get
        {
            Dictionary<string, double> layout = SkinLayout.Over(SkinLayoutValues());
            foreach ((string name, double value) in LayoutPicked ?? [])
            {
                layout[name] = value;
            }

            return layout;
        }
    }

    /// <summary>Sets the player's layout (checked against the parts and their ranges, over the active skin's), or with null goes back to the skin's.</summary>
    public void SetLayout(Dictionary<string, double>? values)
    {
        Notes.Clear();
        if (values is null)
        {
            LayoutPicked = null;
            return;
        }

        Dictionary<string, double> combined = SkinLayoutValues();
        foreach ((string name, double value) in values)
        {
            combined[name] = value;
        }

        List<(string Part, string Problem)> problems = SkinLayout.Problems(combined);
        if (problems.Count > 0)
        {
            Notes.AddRange(problems.Select(problem => problem.Problem));
            return;
        }

        LayoutPicked = values;
    }

    /// <summary>The proportions the active skin sets.</summary>
    internal Dictionary<string, double> SkinLayoutValues()
    {
        return ActiveSkin is var (_, skin)
            && skin.Json.TryGetProperty("layout", out JsonElement layout)
            && layout.ValueKind == JsonValueKind.Object
            ? layout.EnumerateObject()
                .Where(part => part.Name != "preset" && part.Value.ValueKind == JsonValueKind.Number)
                .ToDictionary(part => part.Name, part => part.Value.GetDouble())
            : [];
    }

    /// <summary>Picks an installed skin by ID, or with null goes back to the campaign's own.</summary>
    public void PickSkin(string? id)
    {
        Notes.Clear();
        if (id is null)
        {
            PickedSkin = null;
            return;
        }

        if (Skins.FirstOrDefault(skin => skin.Id == id) is not SkinChoice choice)
        {
            Notes.Add($"'{id}' is not an installed skin; skins are {(Skins.Count == 0 ? "none" : string.Join(", ", Skins.Select(skin => skin.Id)))}.");
            return;
        }

        ModuleSet set = library.Load(choice.Bundle, []);
        if (set.Rules?.Find(DefinitionTypes.Skin, choice.Id, out _) is not Definition skin)
        {
            Notes.AddRange(set.Diagnostics.Select(Describe));
            return;
        }

        PickedSkin = (choice, set, skin);
    }

    public void Refresh()
    {
        Notes.Clear();
        ProjectionCache.LibraryVersion++;
        List<string> refreshProblems = [];
        Campaigns = library.Campaigns(refreshProblems);
        WorkspaceProblems = refreshProblems;
        Notes.AddRange(refreshProblems);
        Skins = library.Skins();
        if (Campaigns.Count == 0)
        {
            Notes.Add($"No campaign modules are in the product's content bundles or its module library ({InstalledModules.DefaultDirectory()}).");
        }
    }

    /// <param name="extensions">Extension IDs to add to the campaign's module set, from those it offers.</param>
    /// <param name="skipTitleScreen">If true, bypasses <see cref="Screen.CampaignTitle"/> and opens directly to <see cref="Screen.Party"/> (used by automated quickstart).</param>
    public void Open(string bundle, ulong seed, IReadOnlyList<string>? extensions = null, bool skipTitleScreen = false)
    {
        Notes.Clear();
        if (WorkspaceProblems.Count > 0)
        {
            Notes.AddRange(WorkspaceProblems);
        }
        if (Campaigns.FirstOrDefault(campaign =>
            string.Equals(campaign.Bundle, bundle, StringComparison.Ordinal)
            || string.Equals(campaign.Id, bundle, StringComparison.OrdinalIgnoreCase)) is not CampaignChoice choice)
        {
            Notes.Add($"'{bundle}' is not one of the campaigns offered.");
            return;
        }

        extensions ??= [];
        if (extensions.FirstOrDefault(id => choice.Extensions.All(offered => offered.Id != id)) is string unknown)
        {
            string offered = choice.Extensions.Count == 0 ? "none" : string.Join(", ", choice.Extensions.Select(offered => offered.Id));
            Notes.Add($"'{unknown}' is not an extension {choice.Title} offers (it offers {offered}).");
            return;
        }

        if (LoadSet(choice.Bundle, extensions) is not ModuleSet set)
        {
            return;
        }

        Set = set;
        CampaignBundle = choice.Bundle;
        Campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single(definition => definition.Module == set.Root!.Id);
        Seed = seed;
        _rolls = 0;
        _draftRolls = 0;
        _draftCreationId = null;
        _draftScores = null;
        NewGameOptionValues.Clear();
        ReplaceParty(CampaignRunner.StartingParty(set.Rules!, Campaign) ?? []);

        Runner?.DisposeSpatial();
        Runner = null;
        _completedCombat = null;
        _completedCombatMetadata = null;
        _shownCombatFacts = 0;
        _shownCombatKey = null;
        if (!skipTitleScreen && HasTitleScreen && Table is null)
        {
            Screen = Screen.CampaignTitle;
            return;
        }

        Screen = Screen.Party;
        RollDraftScores(creation: null, silent: true);
    }

    /// <summary>
    /// Proceeds from <see cref="Screen.CampaignTitle"/> into a new game with optional pre-game option overrides,
    /// seed override, and party creation mode (<c>"standard"</c> / <c>"custom"</c> vs <c>"skip"</c> / <c>"default"</c>).
    /// </summary>
    public void StartNewGame(
        IEngineContext engine,
        IReadOnlyDictionary<string, JsonNode?>? options = null,
        string? partyChoice = null,
        ulong? seedOverride = null)
    {
        Notes.Clear();
        if (Screen != Screen.CampaignTitle || Rules is not RuleSet rules || Campaign is not Definition campaign)
        {
            return;
        }

        NewGameOptionValues.Clear();
        if (options is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> pair in options)
            {
                NewGameOptionValues[pair.Key] = pair.Value?.DeepClone();
            }
        }

        if (seedOverride is ulong customSeed)
        {
            Seed = customSeed;
        }

        CampaignTitleScreenConfig? config = CampaignTitleScreen.Read(rules, campaign);
        string declaredMode = config?.PartyMode ?? ((HasFixedStartingParty || IsPartyFree) ? "skip" : "standard");
        bool usePartyForge = declaredMode switch
        {
            "standard" => true,
            "skip" => false,
            "choice" => string.Equals(partyChoice, "custom", StringComparison.OrdinalIgnoreCase)
                || string.Equals(partyChoice, "standard", StringComparison.OrdinalIgnoreCase),
            _ => !HasFixedStartingParty && !IsPartyFree,
        };

        ReplaceParty(usePartyForge ? [] : CampaignRunner.StartingParty(rules, campaign) ?? []);
        if (!usePartyForge)
        {
            Screen = Screen.Party;
            Begin(engine);
            return;
        }

        _rolls = 0;
        _draftRolls = 0;
        _draftCreationId = null;
        _draftScores = null;
        Screen = Screen.Party;
        RollDraftScores(creation: null, silent: true);
    }

    /// <summary>Returns to the active campaign's <see cref="Screen.CampaignTitle"/> when declared, else quits to <see cref="Screen.Title"/>.</summary>
    public void ReturnToCampaignTitle()
    {
        if (!HasTitleScreen || Set is null || Campaign is null || Rules is null)
        {
            Quit();
            return;
        }

        Notes.Clear();
        LastRefusal = null;
        Recorder.EndSession(this);
        _completedCombat = null;
        _completedCombatMetadata = null;
        _shownCombatFacts = 0;
        _shownCombatKey = null;
        _inventoryMember = null;
        _pendingVideo = null;
        _skipVideoRequested = false;
        _stopVideoRequested = false;
        SetOverlayOpen(false);
        Runner?.DisposeSpatial();
        Runner = null;
        ReplaceParty(CampaignRunner.StartingParty(Rules, Campaign) ?? []);

        Log.Clear();
        TableChat.Clear();
        _sounds.Clear();
        _sceneFacts.Clear();
        Screen = Screen.CampaignTitle;
    }

    /// <summary>Raw rolled draft ability scores for the current roll-based creation method, or null.</summary>
    public IReadOnlyDictionary<string, decimal>? DraftScores => _draftScores;

    /// <summary>The character-creation definition ID that produced <see cref="DraftScores"/>.</summary>
    public string? DraftCreationId => _draftCreationId;

    /// <summary>The sequential roll number for <see cref="DraftScores"/>.</summary>
    public int DraftRollNumber => _draftRolls;

    /// <summary>Rolls a fresh set of draft ability scores for a roll-based creation method without committing a character.</summary>
    public void RollDraftScores(string? creation = null, bool silent = false)
    {
        if (!silent)
        {
            Notes.Clear();
        }

        if (Screen != Screen.Party || Rules is not RuleSet rules)
        {
            return;
        }

        List<ModuleDiagnostic> problems = [];
        int draftRoll = ++_draftRolls;
        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(Seed, $"{CharacterScope}.draft.{draftRoll}");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        Dictionary<string, decimal>? rolled = CharacterRules.RollDraftScores(rules, creation, dice, problems);
        if (rolled is null)
        {
            _draftScores = null;
            _draftCreationId = null;
            if (!silent && problems.Count > 0)
            {
                Notes.AddRange(problems.Select(problem => problem.Message));
            }

            return;
        }

        Definition? chosenCreation = string.IsNullOrWhiteSpace(creation)
            ? CharacterRules.DefaultCreation(rules)
            : rules.Find(DefinitionTypes.CharacterCreation, creation, out _);
        _draftCreationId = chosenCreation?.QualifiedId;
        _draftScores = rolled;
    }

    /// <summary>Rolls a character with the ruleset's character creation.</summary>
    /// <param name="portrait">A portrait asset for the character, or null for none.</param>
    /// <param name="race">The race, or null in a ruleset without races.</param>
    /// <param name="characterClass">The class, or null in a ruleset without classes.</param>
    /// <param name="lifepath">The optional term-by-term career procedure.</param>
    /// <param name="careers">Career IDs, one per term, or one repeated with <paramref name="terms"/>.</param>
    /// <param name="skillTables">Skill-table IDs consumed by the actual term rolls.</param>
    /// <param name="benefits">Cash or material choices consumed by mustering-out rolls.</param>
    /// <param name="terms">Number of repeated terms; zero means one.</param>
    /// <param name="attributes">Scores supplied by an authored point-buy method, when selected.</param>
    /// <param name="priority">Attribute priority supplied by an authored array or arranged-roll method, when selected.</param>
    private readonly List<Character> _pendingReserves = [];

    /// <summary>Stage-by-stage hook-published creation choices and effective budgets from the most recent Roll attempt (R12007-1).</summary>
    public CreationStageMetadata? LastCreationMetadata { get; private set; }

    public void Roll(IEngineContext engine, string name, string? race, string? characterClass, string? portrait = null, IReadOnlyList<string>? features = null, IReadOnlyList<string>? boosts = null, IReadOnlyList<SkillAllocation>? skillPoints = null, string? creation = null, string? lifepath = null, IReadOnlyList<string>? careers = null, IReadOnlyList<string>? skillTables = null, IReadOnlyList<string>? benefits = null, int terms = 0, IReadOnlyDictionary<string, decimal>? attributes = null, IReadOnlyList<string>? priority = null, IReadOnlyDictionary<string, string>? traits = null)
    {
        Notes.Clear();
        if (Screen != Screen.Party)
        {
            Notes.Add("Open a campaign before making characters.");
            return;
        }

        RuleSet rules = Set!.Rules!;
        List<ModuleDiagnostic> problems = [];
        Definition? chosen = null;
        if (!string.IsNullOrWhiteSpace(portrait) && (chosen = CharacterRules.FindPortrait(rules, portrait, problems)) is null)
        {
            Notes.AddRange(problems.Select(problem => problem.Message));
            return;
        }

        int roll = ++_rolls;
        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(Seed, $"{CharacterScope}.{roll}");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        Character? character = CharacterRules.CreateWithMetadata(rules, Character.StampsOf(Set!), new CreationRequest(name, characterClass, race, Creation: creation, Attributes: attributes, Priority: priority, SkillPoints: skillPoints, Features: features, Boosts: boosts, Lifepath: lifepath, Careers: careers, SkillTables: skillTables, Benefits: benefits, Terms: terms, Traits: traits), dice, problems, out CreationStageMetadata? creationMeta);
        LastCreationMetadata = creationMeta;
        if (character is null)
        {
            Notes.AddRange(problems.Select(problem => problem.Message));
            Notes.Add($"Roll again for new scores (seed {Seed}, roll {roll}).");
            return;
        }

        // Preserve any starting_kits / creation-hook portrait when no explicit portrait was supplied (R12007-4).
        if (chosen is not null)
        {
            character.Portrait = chosen;
        }

        Party.Add(character);
        UpsertStable(engine, character, announce: false);
        string kind = string.Join(" ", new[] { character.Race?.Name, character.Class?.Name }.Where(part => part is not null));
        Notes.Add($"Rolled {character.Name}{(kind.Length > 0 ? $", a {kind}" : "")} (seed {Seed}, roll {roll}).");
        RollDraftScores(creation, silent: true);
    }

    /// <summary>Durably marks a stable character entry active or inactive and persists to the character stable (R12007-10, R12007-15).</summary>
    public void SetStableActive(IEngineContext engine, string stableId, bool active)
    {
        Notes.Clear();
        int maxActive = Campaign is not null ? PartyDomain.SizeOf(Campaign).Max : CharacterRoster.DefaultMaxActive;
        if (maxActive <= 0)
        {
            maxActive = CharacterRoster.DefaultMaxActive;
        }

        ModuleStamp? rulesetScope = Set is not null ? Character.RulesetStampOf(Set) : null;
        if (!CharacterRoster.TrySetActive(Stable, stableId, active, out StableEntry? updated, out string? error, maxActive, rulesetScope))
        {
            Notes.Add(error!);
            return;
        }

        CharacterStable.Save(engine, this);
        Notes.Add(active
            ? $"Marked {updated!.Name} active in the character roster."
            : $"Moved {updated!.Name} to roster reserve.");
    }

    /// <summary>
    /// Starts the party over with <paramref name="members"/>. Seats stay at the table, but no player's
    /// characters are here any more; away from a hosted game the new ones are the host's, as when a seat first joins.
    /// </summary>
    private void ReplaceParty(IReadOnlyList<Character> members)
    {
        Party.Clear();
        Party.AddRange(members);
        _pendingReserves.Clear();
        LastCreationMetadata = null;
        Table?.PartyReplaced();
        if (!Hosting.Active)
        {
            for (int index = 0; index < members.Count; index++)
            {
                Table?.Claim(PartyTable.HostMember, index);
            }
        }
    }

    /// <summary>Loads the persisted active roster selection into the starting party and puts remaining compatible stable entries into reserves (R12007-2, R12007-16).</summary>
    public void LoadActiveRoster()
    {
        Notes.Clear();
        if (Screen != Screen.Party || Set is null || Campaign is null)
        {
            Notes.Add("Open a campaign before loading the active roster.");
            return;
        }

        List<ModuleDiagnostic> problems = [];
        List<string> importLog = [];
        Dictionary<Character, string> stableIds = [];
        if (CharacterRoster.LoadStartingPartyAndReserves(Set, Campaign, Stable, problems, importLog, stableIds) is not (List<Character> activeParty, List<Character> reserves))
        {
            Notes.AddRange(problems.Select(problem => problem.Message));
            return;
        }

        ReplaceParty(activeParty);
        foreach (Character member in activeParty)
        {
            if (stableIds.TryGetValue(member, out string? stableId))
            {
                _stableLinks[member] = stableId;
            }
        }

        _pendingReserves.AddRange(reserves);
        Notes.Add($"Loaded {activeParty.Count} active party member{(activeParty.Count == 1 ? "" : "s")} and {reserves.Count} reserve{(reserves.Count == 1 ? "" : "s")} from the character roster.");
        foreach (string line in importLog)
        {
            Notes.Add($"Import log: {line}");
        }
    }

    /// <summary>Imports a character from the player's stable into the open campaign's party using best-effort mapping.</summary>
    public void ImportFromStable(string stableId)
    {
        Notes.Clear();
        if (Screen != Screen.Party || Set is null || Campaign is null)
        {
            Notes.Add("Open a campaign before importing a character from your stable.");
            return;
        }

        int maxParty = PartyDomain.SizeOf(Campaign).Max;
        if (Party.Count >= maxParty)
        {
            Notes.Add($"{Campaign.Name} allows at most {maxParty} party members.");
            return;
        }

        if (Stable.FirstOrDefault(entry => entry.Id == stableId) is not StableEntry entry)
        {
            Notes.Add($"Character '{stableId}' was not found in the character stable.");
            return;
        }

        using JsonDocument doc = JsonDocument.Parse(entry.Data.ToJsonString());
        CharacterImportResult result = CharacterImport.Import(doc.RootElement, entry.Name, Set, Campaign, knownRuleset: entry.RulesetStamp);
        if (!result.Succeeded)
        {
            Notes.AddRange(result.Problems.Select(problem => problem.Message));
            return;
        }

        Character imported = result.Character!;
        Party.Add(imported);
        _stableLinks[imported] = entry.Id;
        string kind = string.Join(" ", new[] { imported.Race?.Name, imported.Class is not null ? $"{imported.Class.Name} {imported.Level}" : $"Level {imported.Level}" }.Where(part => !string.IsNullOrWhiteSpace(part)));
        Notes.Add($"Imported {imported.Name} ({kind}) from the character stable.");
        foreach (string line in result.Log)
        {
            Notes.Add($"Import log: {line}");
        }
    }

    /// <summary>Imports a character from raw JSON text into the active party (on Party screen) or directly into the stable (on Title screen).</summary>
    public void ImportCharacterJson(IEngineContext engine, string rawJson)
    {
        Notes.Clear();
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            Notes.Add("Paste character JSON to import.");
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson);
        }
        catch (JsonException exception)
        {
            Notes.Add($"Character JSON is invalid: {exception.Message}");
            return;
        }

        using (doc)
        {
            if (Screen == Screen.Party && Set is not null && Campaign is not null)
            {
                int maxParty = PartyDomain.SizeOf(Campaign).Max;
                if (Party.Count >= maxParty)
                {
                    Notes.Add($"{Campaign.Name} allows at most {maxParty} party members.");
                    return;
                }

                CharacterImportResult result = CharacterImport.Import(doc.RootElement, "imported-character.json", Set, Campaign);
                if (!result.Succeeded)
                {
                    Notes.AddRange(result.Problems.Select(problem => problem.Message));
                    return;
                }

                Character imported = result.Character!;
                Party.Add(imported);
                UpsertStable(engine, imported, announce: false);
                Notes.Add($"Imported {imported.Name} (Level {imported.Level}) from JSON and added to your stable.");
                foreach (string line in result.Log)
                {
                    Notes.Add($"Import log: {line}");
                }

                return;
            }

            // Title screen: store raw ruleset-bound character JSON into the stable if it names a ruleset stamp.
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("name", out JsonElement nameEl) || nameEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(nameEl.GetString())
                || !root.TryGetProperty("modules", out JsonElement modsEl) || modsEl.ValueKind != JsonValueKind.Array || modsEl.GetArrayLength() == 0)
            {
                Notes.Add("Character JSON must be an object with \"name\" and \"modules\".");
                return;
            }

            JsonElement firstMod = modsEl[0];
            if (firstMod.ValueKind != JsonValueKind.Object
                || !firstMod.TryGetProperty("id", out JsonElement modIdEl) || modIdEl.ValueKind != JsonValueKind.String
                || !firstMod.TryGetProperty("version", out JsonElement modVerEl) || modVerEl.ValueKind != JsonValueKind.String
                || !ModuleVersion.TryParse(modVerEl.GetString()!, out ModuleVersion modVersion))
            {
                Notes.Add("Character JSON \"modules[0]\" must name the baseline ruleset id and version.");
                return;
            }

            int level = root.TryGetProperty("levels", out JsonElement levelsEl) && levelsEl.ValueKind == JsonValueKind.Array
                ? Math.Max(1, levelsEl.GetArrayLength())
                : 1;
            string name = nameEl.GetString()!;
            string rulesetId = modIdEl.GetString()!;
            string? raceName = root.TryGetProperty("race", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString()!.Split(':')[^1] : null;
            string? className = root.TryGetProperty("levels", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.Array && lEl.GetArrayLength() > 0 && lEl[0].TryGetProperty("class", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String
                ? $"{cEl.GetString()!.Split(':')[^1]} {level}"
                : $"Level {level}";
            string id = $"{new string(name.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-')}-{Stable.Count + 1}";
            while (Stable.Any(existing => existing.Id == id))
            {
                id += "x";
            }

            StableEntry entry = new(
                id,
                rulesetId,
                modVersion,
                rulesetId,
                name,
                raceName,
                className,
                level,
                root.TryGetProperty("portrait", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null,
                "Imported JSON",
                DateTimeOffset.UtcNow,
                System.Text.Json.Nodes.JsonNode.Parse(root.GetRawText())!.AsObject());
            Stable.Insert(0, entry);
            CharacterStable.Save(engine, this);
            Notes.Add($"Added {entry.Name} ({entry.RulesetId} {entry.RulesetVersion}) to the character stable.");
        }
    }

    /// <summary>Exports one party member (during party creation or play) back to the player's persistent stable.</summary>
    public void SaveMemberToStable(IEngineContext engine, int member)
    {
        Notes.Clear();
        IReadOnlyList<Character>? active = ActivePartyList();
        if (Set is null || active is null || member < 0 || member >= active.Count)
        {
            Notes.Add("Choose an active party member to save to the character stable.");
            return;
        }

        UpsertStable(engine, active[member], announce: true);
    }

    /// <summary>A campaign plays copies of the characters it is given; the copies save back to the stable entries the originals came from.</summary>
    private void KeepStableLinks(IReadOnlyList<Character> given, IReadOnlyList<Character> playing)
    {
        for (int index = 0; index < given.Count; index++)
        {
            if (StableIdOf(given[index]) is string stableId)
            {
                _stableLinks[playing[index]] = stableId;
            }
        }
    }

    /// <summary>Exports every member of the active party back to the player's persistent character stable.</summary>
    public void ExportPartyToStable(IEngineContext engine)
    {
        Notes.Clear();
        IReadOnlyList<Character>? active = ActivePartyList();
        if (Set is null || active is null || active.Count == 0)
        {
            Notes.Add("There are no active party members to export.");
            return;
        }

        int saved = 0;
        foreach (Character member in active)
        {
            if (UpsertStableEntryOnly(member) is not null)
            {
                saved++;
            }
        }

        CharacterStable.Save(engine, this);
        Notes.Add($"Exported {saved} character{(saved == 1 ? "" : "s")} to the character stable.");
    }

    /// <summary>Removes one entry from the player's character stable.</summary>
    public void RemoveFromStable(IEngineContext engine, string stableId)
    {
        Notes.Clear();
        int removed = Stable.RemoveAll(entry => entry.Id == stableId);
        if (removed == 0)
        {
            Notes.Add($"Character '{stableId}' was not found in the stable.");
            return;
        }

        CharacterStable.Save(engine, this);
        Notes.Add("Removed character from the stable.");
    }

    private IReadOnlyList<Character>? ActivePartyList() => Screen switch
    {
        Screen.Party => Party,
        Screen.Play or Screen.Combat => Runner?.State.Party,
        _ => null,
    };

    private void UpsertStable(IEngineContext engine, Character character, bool announce)
    {
        StableEntry? entry = UpsertStableEntryOnly(character);
        if (entry is null)
        {
            return;
        }

        CharacterStable.Save(engine, this);
        if (announce)
        {
            Notes.Add($"Saved {entry.Name} ({entry.ClassText}) to the character stable.");
        }
    }

    private StableEntry? UpsertStableEntryOnly(Character character)
    {
        if (Set is null || Character.RulesetStampOf(Set) is null)
        {
            return null;
        }

        string? existingId = StableIdOf(character);
        StableEntry entry = CharacterRoster.CreateEntry(Set, character, existingId, Campaign?.Name, Stable);
        int existingIndex = Stable.FindIndex(item => item.Id == entry.Id);
        if (existingIndex >= 0)
        {
            // R12007-10: Preserve the persisted active roster selection across in-game edits/upserts.
            entry = entry with { Active = Stable[existingIndex].Active };
            Stable[existingIndex] = entry;
        }
        else
        {
            Stable.Insert(0, entry);
        }

        _stableLinks[character] = entry.Id;
        return entry;
    }

    public void Drop(int member)
    {
        Notes.Clear();
        if (Screen == Screen.Party && member >= 0 && member < Party.Count)
        {
            Party.RemoveAt(member);
        }
    }

    /// <summary>Swaps two party positions (0-based) in party setup or during exploration.</summary>
    public bool Reorder(IEngineContext engine, int from, int to)
    {
        Notes.Clear();
        if (from == to)
        {
            return false;
        }

        if (Screen == Screen.Party)
        {
            if (from < 0 || from >= Party.Count || to < 0 || to >= Party.Count)
            {
                Notes.Add($"Party members are numbered 1 to {Party.Count}.");
                return false;
            }

            (Party[from], Party[to]) = (Party[to], Party[from]);
            return true;
        }

        if (Screen == Screen.Play && Runner is not null)
        {
            int countBefore = Runner.State.Party.Count;
            if (from < 0 || from >= countBefore || to < 0 || to >= countBefore)
            {
                Notes.Add($"Party members are numbered 1 to {countBefore}.");
                return false;
            }

            Character firstBefore = Runner.State.Party[from];
            Execute(engine, $"reorder {from + 1} {to + 1}");
            return ReferenceEquals(Runner.State.Party[to], firstBefore);
        }

        Notes.Add("You cannot reorder the party right now.");
        return false;
    }

    /// <summary>Commits one party member's staged profession and personal skill choices.</summary>
    public void SpendSkillPoints(IEngineContext engine, int member, IReadOnlyList<SkillAllocation> allocations)
    {
        Notes.Clear();
        if (Screen != Screen.Party || member < 0 || member >= Party.Count)
        {
            Notes.Add("Choose a party member after opening a campaign before spending skill points.");
            return;
        }

        Character character = Party[member];
        List<ModuleDiagnostic> problems = [];
        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(Seed, $"{CharacterScope}.skills.{member}");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        if (!CharacterRules.ApplySkillPoints(Rules!, character, allocations, dice, problems))
        {
            Notes.AddRange(problems.Select(problem => problem.Message));
            return;
        }

        Notes.Add($"Committed staged skill points for {character.Name}.");
    }

    /// <summary>Gives a party member an item, or takes it back when they have it.</summary>
    public void Equip(int member, string item)
    {
        Notes.Clear();
        if (Screen != Screen.Party || member < 0 || member >= Party.Count)
        {
            return;
        }

        if (Rules!.Find(DefinitionTypes.Item, item, out string? problem) is not Definition found)
        {
            Notes.Add(problem!);
            return;
        }

        ItemList equipment = Party[member].Equipment;
        if (equipment.Remove(found))
        {
            return;
        }

        if (CharacterRules.EquipmentProblem(Rules, Party[member], found) is string refused)
        {
            Notes.Add(refused);
            return;
        }

        equipment.Add(found);
    }

    /// <summary>
    /// Sets the spells a party member knows, while making the party or between
    /// fights in play; a list Core refuses leaves them as they were.
    /// </summary>
    public void SetSpells(int member, IReadOnlyList<string> spells)
    {
        Notes.Clear();
        IReadOnlyList<Character>? party = Screen switch
        {
            Screen.Party => Party,
            Screen.Play => Runner!.State.Party,
            _ => null,
        };
        if (party is null || member < 0 || member >= party.Count)
        {
            return;
        }

        List<ModuleDiagnostic> problems = [];
        if (!CharacterRules.SetSpells(Rules!, party[member], spells, problems))
        {
            Notes.AddRange(problems.Select(problem => problem.Message));
        }
    }

    /// <summary>
    /// Sets the copies a party member memorises each day (an empty list: its
    /// known spells in order). Making the party, they are prepared at once; in
    /// play, the spells domain's <c>memorise</c> command sets them for the next
    /// rest that prepares spells.
    /// </summary>
    public void SetMemorised(IEngineContext engine, int member, IReadOnlyList<string> spells)
    {
        if (Screen == Screen.Play)
        {
            Execute(engine, string.Join(' ', ["memorise", (member + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), .. spells]));
            return;
        }

        Notes.Clear();
        IReadOnlyList<Character>? party = Screen switch
        {
            Screen.Party => Party,
            Screen.Play => Runner!.State.Party,
            _ => null,
        };
        if (party is null || member < 0 || member >= party.Count)
        {
            return;
        }

        List<ModuleDiagnostic> problems = [];
        if (!CharacterRules.SetMemorised(Rules!, party[member], spells, problems, prepareNow: Screen == Screen.Party))
        {
            Notes.AddRange(problems.Select(problem => problem.Message));
        }
    }

    public void Begin(IEngineContext engine)
    {
        Notes.Clear();
        if (WorkspaceProblems.Count > 0)
        {
            Notes.AddRange(WorkspaceProblems);
        }
        if (Screen != Screen.Party)
        {
            return;
        }

        Definition campaign = Campaign!;
        (int min, int max) = PartyDomain.SizeOf(campaign);
        if (Party.Count < min || Party.Count > max)
        {
            Notes.Add($"{campaign.Name} takes a party of {min} to {max}; this one has {Party.Count}.");
            return;
        }

        // A new campaign starts from the module set's rules, whatever an earlier one generated.
        RuleSet rules = Set!.Rules!;
        try
        {
            List<string>? initialPartyJson = !HasFixedStartingParty
                ? Party.Select(CharacterFile.ToJson).ToList()
                : null;
            Runner?.DisposeSpatial();
            Runner = new CampaignRunner(rules, CampaignRunner.NewState(rules, campaign, Party, Seed, roster: _pendingReserves.Count > 0 ? _pendingReserves : null))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
                HostFillsVoxels = true,
                DeferNavigation = true,
                VerboseFeedbackOverride = VerboseJournalPicked,
            };
            KeepStableLinks(Party, Runner.State.Party);
            KeepStableLinks(_pendingReserves, Runner.State.Roster);
            _pendingReserves.Clear();
            // The Game is the ordinary player-facing host, so party actors
            // wait for a visible choice. Core still owns every rule and
            // automatically advances eligible non-party actors.
            Runner.DefaultCombatControl = CombatControlMode.Manual;
            _completedCombat = null;
            _completedCombatMetadata = null;
            _shownCombatFacts = 0;
            _shownCombatKey = null;
            Log.Clear();
            _inventoryMember = null;
            LastRefusal = null;
            Screen = Screen.Play;
            ApplyAllModuleOptions();
            CampaignTitleScreen.ApplyNewGameState(Runner, NewGameOptionValues);
            Record(null, Runner.Begin(DeterministicRandom.Shared));
            ApplyAllModuleOptions();
            List<PlayFact> newGameFacts = [];
            CampaignTitleScreen.ApplyNewGameCommands(Runner, NewGameOptionValues, DeterministicRandom.Shared, newGameFacts);
            if (newGameFacts.Count > 0)
            {
                Record(null, newGameFacts);
            }

            SyncCombat(engine);
            Recorder.StartSession(this, initialPartyJson);
        }
        catch (RuleFailure failure)
        {
            Notes.Add(Describe(failure.Diagnostic));
        }
    }

    /// <summary>
    /// Runs one play command, including movement, search, door opening, event choices and status.
    /// Returns the resolved canonical command(s) when optional Sir routing auto-executed a parser miss
    /// (or confirmed a pending suggestion) so <see cref="SessionRecorder"/> records the deterministic lines.
    /// </summary>
    public IReadOnlyList<string>? Execute(IEngineContext engine, string command)
    {
        _passedTime = false;
        Notes.Clear();
        LastRefusal = null;

        // A failed wake stops a fight too, so its commands are taken from there.
        bool simulation = CampaignRunner.SplitWords(command) is [string verb, ..] && verb.Equals("simulation", StringComparison.OrdinalIgnoreCase);
        if (Screen == Screen.Combat && !simulation)
        {
            LastRefusal = "Continue past the fight first.";
            Notes.Add(LastRefusal);
            return null;
        }

        if (Screen is not (Screen.Play or Screen.Combat))
        {
            LastRefusal = $"Cannot run play commands on the {Screen.ToString().ToLowerInvariant()} screen.";
            return null;
        }

        string trimmed = command.Trim();
        IReadOnlyList<string>? resolvedCanonical = null;
        if (PendingSirSuggestion is string pending
            && (string.Equals(trimmed, "confirm", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "y", StringComparison.OrdinalIgnoreCase)))
        {
            command = pending;
            trimmed = pending;
            resolvedCanonical = [pending];
        }

        PendingSirSuggestion = null;
        PendingSirConfidence = null;

        if (string.Equals(trimmed, "pause", StringComparison.OrdinalIgnoreCase))
        {
            SetClockPaused(true);
            Log.Add("Clock paused.");
            return resolvedCanonical;
        }

        if (string.Equals(trimmed, "resume", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "unpause", StringComparison.OrdinalIgnoreCase))
        {
            SetClockPaused(false);
            Log.Add("Clock resumed.");
            return resolvedCanonical;
        }

        try
        {
            CampaignRunner runner = Runner!;
            int commandsBefore = runner.State.Commands;
            bool passesTime = runner.PassesTime(command);
            long before = runner.Step;
            long beforePresent = runner.State.Clock.PresentMs;
            long beforeJump = runner.State.Clock.JumpMs;
            int answered = runner.InterruptionsAnswered;
            List<PlayFact> facts = runner.Execute(command, DeterministicRandom.Shared);

            if (runner.LastFastSystemicMatch is { } fastMatch && Helpers.IsOsirisActive)
            {
                RecordFastSystemicAudit(runner, trimmed, fastMatch);
            }
            else if (runner.LastSystemicNoMatchingRule is { } missedRule && Helpers.IsOsirisActive && resolvedCanonical is null)
            {
                TryResolveOsirisIntent(runner, trimmed, missedRule.Verb, missedRule.SubjectToken, missedRule.TargetToken, ref facts);
            }
            else if (runner.LastCommandMissedParser && Helpers.IsSirActive && resolvedCanonical is null)
            {
                ParserContextSnapshot snap = runner.CaptureParserContext();
                SirContext sirContext = new(
                    Mode: snap.Mode,
                    Area: snap.Area,
                    Location: snap.Location,
                    ValidCommands: snap.ValidCommands,
                    Targets: snap.Targets,
                    Exits: snap.Exits,
                    RecentText: Log.TakeLast(4).ToList());
                SirDecision decision = Helpers.RouteSirSync(trimmed, sirContext);
                if (decision.Outcome == SirOutcome.AutoExecute && !string.IsNullOrWhiteSpace(decision.CanonicalCommand))
                {
                    IReadOnlyList<string> cmds = decision.Commands is { Count: > 0 } ? decision.Commands : [decision.CanonicalCommand];
                    runner.State.Commands = commandsBefore;
                    passesTime = false;
                    before = runner.Step;
                    beforePresent = runner.State.Clock.PresentMs;
                    beforeJump = runner.State.Clock.JumpMs;
                    answered = runner.InterruptionsAnswered;
                    List<PlayFact> routedFacts = [];
                    List<string> executedCmds = [];
                    bool anyAccepted = false;
                    foreach (string canonical in cmds)
                    {
                        if (runner.PassesTime(canonical))
                        {
                            passesTime = true;
                        }

                        List<PlayFact> stepFacts = runner.Execute(canonical, DeterministicRandom.Shared);
                        if (runner.LastFastSystemicMatch is { } routedFast && Helpers.IsOsirisActive)
                        {
                            RecordFastSystemicAudit(runner, canonical, routedFast);
                        }
                        else if (runner.LastSystemicNoMatchingRule is { } routedMiss && Helpers.IsOsirisActive)
                        {
                            TryResolveOsirisIntent(runner, canonical, routedMiss.Verb, routedMiss.SubjectToken, routedMiss.TargetToken, ref stepFacts);
                        }
                        else if (runner.LastCommandMissedParser)
                        {
                            break;
                        }

                        anyAccepted = true;
                        executedCmds.Add(canonical);
                        routedFacts.AddRange(stepFacts);
                    }

                    if (anyAccepted)
                    {
                        string joined = string.Join(" ; ", executedCmds);
                        command = joined;
                        facts = routedFacts;
                        resolvedCanonical = executedCmds;
                        Notes.Add($"Sir routed '{trimmed}' → '{joined}' ({decision.Confidence:P0}).");
                    }
                }
                else if (decision.Outcome == SirOutcome.Confirm && !string.IsNullOrWhiteSpace(decision.CanonicalCommand))
                {
                    PendingSirSuggestion = decision.CanonicalCommand;
                    PendingSirConfidence = decision.Confidence;
                    Notes.Add($"Sir suggests '{decision.CanonicalCommand}' ({decision.Confidence:P0}) — type 'confirm' to run it.");
                }
                else if (decision.Outcome == SirOutcome.Clarify && !string.IsNullOrWhiteSpace(decision.ClarificationMessage))
                {
                    bool escalated = Helpers.IsOsirisActive
                        && RustyTales.Core.Domains.Systemic.SystemicDomain.TryParseOsirisCandidate(
                            trimmed,
                            out string cVerb,
                            out string? cSubj,
                            out string cTarg)
                        && TryResolveOsirisIntent(runner, trimmed, cVerb, cSubj, cTarg, ref facts);
                    if (!escalated)
                    {
                        Notes.Add($"Sir: {decision.ClarificationMessage}");
                    }
                }
                else if (decision.Outcome == SirOutcome.UnmappedIntent && decision.UnmappedIntent is { } unmapped)
                {
                    if (!TryResolveOsirisIntent(runner, trimmed, unmapped.Verb, unmapped.Item, unmapped.Target, ref facts))
                    {
                        string reason = string.IsNullOrWhiteSpace(unmapped.Reason) ? "no matching command exists here" : unmapped.Reason;
                        Notes.Add($"Sir: '{unmapped.Verb}' isn't available here ({reason}).");
                    }
                }
            }
            else if (runner.LastCommandMissedParser
                && Helpers.IsOsirisActive
                && !Helpers.IsSirActive
                && resolvedCanonical is null
                && RustyTales.Core.Domains.Systemic.SystemicDomain.TryParseOsirisCandidate(
                    trimmed,
                    out string directVerb,
                    out string? directSubj,
                    out string directTarg))
            {
                TryResolveOsirisIntent(runner, trimmed, directVerb, directSubj, directTarg, ref facts);
            }

            Record(command, facts);

            // A wait's steps are recorded in place of its words. Any other command that
            // moved the clock did so in a stepped area, running it until the party was
            // free, and its words replay those steps themselves. So do a wait's when it did
            // not pass whole: a group's wake failed, something asked for the player, or
            // there was too much work for one update. They also hold the time still to pass.
            bool recordedWait = passesTime && !runner.TimeStopped && !runner.StillPassing && runner.InterruptionsAnswered == answered && runner.State.Clock.JumpMs == beforeJump && runner.State.Clock.PresentMs > beforePresent;
            if (recordedWait)
            {
                Recorder.AddClockTime(runner.State.Clock.PresentMs - beforePresent, before);
            }

            _passedTime = recordedWait;
            SyncCombat(engine);
            return resolvedCanonical;
        }
        catch (RuleFailure failure)
        {
            LastRefusal = Describe(failure.Diagnostic);
            Notes.Add(LastRefusal);
            return null;
        }
    }

    private void RecordFastSystemicAudit(
        CampaignRunner runner,
        string rawInput,
        CampaignRunner.SystemicNoMatchingRule match)
    {
        RustyTales.Core.Domains.Systemic.SystemicAdjudicationSnapshot? snap =
            RustyTales.Core.Domains.Systemic.OsirisSystemicBridge.CaptureContext(
                runner,
                match.Verb,
                match.SubjectToken,
                match.TargetToken);
        if (snap is null)
        {
            return;
        }

        OsirisAdjudicationRequest req = ToOsirisRequest(rawInput, snap);
        Helpers.RecordFastRuleAudit(
            req.ModuleId,
            req.Verb,
            rawInput,
            OsirisRulingCache.ComputeStateKey(req),
            OsirisVerdict.Matched,
            0.05);
    }

    private bool TryResolveOsirisIntent(
        CampaignRunner runner,
        string rawInput,
        string verb,
        string? subjectToken,
        string? targetToken,
        ref List<PlayFact> facts)
    {
        if (!Helpers.IsOsirisActive)
        {
            return false;
        }

        RustyTales.Core.Domains.Systemic.SystemicAdjudicationSnapshot? snap =
            RustyTales.Core.Domains.Systemic.OsirisSystemicBridge.CaptureContext(
                runner,
                verb,
                subjectToken,
                targetToken);
        if (snap is null)
        {
            return false;
        }

        OsirisAdjudicationRequest req = ToOsirisRequest(rawInput, snap);
        OsirisAdjudication ruling = Helpers.AdjudicateOsirisSync(req);
        if (ruling.Verdict == OsirisVerdict.Matched && ruling.Operations.Count > 0)
        {
            List<RustyTales.Core.Domains.Systemic.SystemicClosedOp> ops = ruling.Operations
                .Select(o => new RustyTales.Core.Domains.Systemic.SystemicClosedOp(
                    o.Op, o.To, o.Stimulus, o.Amount, o.Condition, o.Item, o.Count, o.Key, o.Value, o.Text))
                .ToList();
            string pathTag = ruling.Path == OsirisDecisionPath.Cache ? "cache" : "osiris";
            facts = RustyTales.Core.Domains.Systemic.OsirisSystemicBridge.ApplyClosedOps(
                runner,
                snap,
                ops,
                ruling.ConsumeSubject,
                ruling.NarrationText,
                DeterministicRandom.Shared,
                $"osiris:{pathTag}");
            Notes.Add($"Osiris [{pathTag}]: {ruling.NarrationText}");
            return true;
        }

        if (ruling.Verdict == OsirisVerdict.Invalid && !string.IsNullOrWhiteSpace(ruling.InvalidReason))
        {
            facts = [new RefusedFact(ruling.InvalidReason)];
            Notes.Add($"Osiris: {ruling.InvalidReason}");
            return true;
        }

        if (ruling.Verdict == OsirisVerdict.MissingVocabulary)
        {
            string concepts = ruling.MissingConcepts is { Count: > 0 } ? string.Join(", ", ruling.MissingConcepts) : "unknown";
            string effect = string.IsNullOrWhiteSpace(ruling.SuggestedEffect) ? "unrepresented interaction" : ruling.SuggestedEffect;
            Notes.Add($"Osiris [missing_vocabulary]: needs [{concepts}] — {effect}");
            return true;
        }

        return false;
    }

    private static OsirisAdjudicationRequest ToOsirisRequest(
        string rawInput,
        RustyTales.Core.Domains.Systemic.SystemicAdjudicationSnapshot snap)
    {
        static OsirisEntitySnapshot MapEntity(RustyTales.Core.Domains.Systemic.SystemicEntitySnapshot e) =>
            new(e.Id, e.Name, e.Kind, e.Tags, e.Conditions, e.Material, e.State, e.Sealed, e.Contents, e.Description);

        return new OsirisAdjudicationRequest(
            snap.ModuleId,
            snap.Verb,
            rawInput,
            snap.Subject is null ? null : MapEntity(snap.Subject),
            MapEntity(snap.Target),
            snap.NearbyEntities.Select(MapEntity).ToList(),
            snap.Stimuli.Select(s => new OsirisVocabStimulus(s.Id, s.Name, s.Description)).ToList(),
            snap.Conditions.Select(c => new OsirisVocabCondition(c.Id, c.Name, c.Description)).ToList(),
            snap.Materials.Select(m => new OsirisVocabMaterial(m.Id, m.Tag, m.Reactions)).ToList(),
            snap.ItemIds,
            snap.WorldExceptionTags,
            snap.Flows is null
                ? null
                : new OsirisFlowsContext(
                    snap.Flows.BurningVoxels,
                    snap.Flows.BurningKw,
                    snap.Flows.SmokeGrams,
                    snap.Flows.WaterCubicMetres,
                    snap.Flows.LocalNote));
    }

    private bool _passedTime;

    /// <summary>
    /// Whether the play command just run passed game time (<c>wait</c>, <c>tick</c>)
    /// and moved the clock; the recorder writes the steps it ran, not its words,
    /// and asks once.
    /// </summary>
    public bool TakePassedTime()
    {
        bool passed = _passedTime;
        _passedTime = false;
        return passed;
    }

    /// <summary>Changes the Core controller for one live combatant.</summary>
    public void SetCombatController(IEngineContext engine, string actorId, CombatControlMode mode)
    {
        Notes.Clear();
        LastRefusal = null;
        if (Screen != Screen.Combat || Runner?.State.PendingCombat is null)
        {
            LastRefusal = "No live combat is waiting for a controller choice.";
            Notes.Add(LastRefusal);
            return;
        }

        try
        {
            PendingCombatState? before = Runner.State.PendingCombat;
            ApplyCombat(Runner.Fights.SetCombatController(actorId, mode, DeterministicRandom.Shared), before);
        }
        catch (RuleFailure failure)
        {
            LastRefusal = Describe(failure.Diagnostic);
            Notes.Add(LastRefusal);
        }
    }

    /// <summary>Submits an ordinary action through the Core live combat owner.</summary>
    public void CombatAction(IEngineContext engine, CombatCommand.UseAction action)
    {
        SubmitCombat(engine, action);
    }

    /// <summary>Takes back a fighter's orders for a round of simultaneous turns.</summary>
    public void CombatTakeBack(IEngineContext engine, string actorId)
    {
        SubmitCombat(engine, new CombatCommand.TakeBack(actorId));
    }

    /// <summary>Starts a round of simultaneous turns with the orders given so far.</summary>
    public void CombatReady(IEngineContext engine)
    {
        SubmitCombat(engine, new CombatCommand.Ready());
    }

    /// <summary>Ends the active actor's turn without spending a future action.</summary>
    public void CombatEndTurn(IEngineContext engine, string actorId)
    {
        SubmitCombat(engine, new CombatCommand.EndTurn(actorId));
    }

    /// <summary>Accepts or declines the current optional live decision.</summary>
    public void CombatDecide(IEngineContext engine, string decisionId, string? optionId)
    {
        SubmitCombat(engine, new CombatCommand.Decide(decisionId, optionId));
    }

    /// <summary>Goes on with a fight that stopped partway through a turn's time.</summary>
    public void CombatContinue() => RunCombat(fights => fights.ResumeCombat(DeterministicRandom.Shared));

    private void SubmitCombat(IEngineContext engine, CombatCommand command) =>
        RunCombat(fights => fights.SubmitCombat(command, DeterministicRandom.Shared));

    private void RunCombat(Func<RustyTales.Core.Domains.Fights, CampaignCombatCommandResult> step)
    {
        Notes.Clear();
        LastRefusal = null;
        if (Screen != Screen.Combat || Runner?.State.PendingCombat is null)
        {
            LastRefusal = "No live combat is waiting for a command.";
            Notes.Add(LastRefusal);
            return;
        }

        try
        {
            PendingCombatState? before = Runner.State.PendingCombat;
            ApplyCombat(step(Runner.Fights), before);
        }
        catch (RuleFailure failure)
        {
            LastRefusal = Describe(failure.Diagnostic);
            Notes.Add(LastRefusal);
        }
    }

    private void ApplyCombat(CampaignCombatCommandResult result, PendingCombatState? before)
    {
        AppendCombatFacts(result.Observation, Runner?.State.PendingCombat ?? before);
        Record(null, result.Facts);
        if (!result.Accepted && result.Reason is string reason)
        {
            LastRefusal = reason;
            Notes.Add(reason);
        }

        // A finished fight stays on the combat view until the player continues.
        Screen = Runner?.State.PendingCombat is not null || _completedCombat is not null ? Screen.Combat : Screen.Play;
    }

    private void SyncCombat(IEngineContext engine)
    {
        if (Runner?.State.PendingCombat is not null)
        {
            CombatObservation? observation = Runner.Fights.ObserveCombat(DeterministicRandom.Shared);
            if (observation is not null)
            {
                AppendCombatFacts(observation, Runner.State.PendingCombat);
                Screen = Screen.Combat;
            }

            return;
        }

        if (_completedCombat is null && Screen == Screen.Combat)
        {
            Screen = Screen.Play;
        }
    }

    private void AppendCombatFacts(CombatObservation observation, PendingCombatState? pending)
    {
        string? key = pending?.Continuation.RandomScope;
        if (key is not null && key != _shownCombatKey)
        {
            _shownCombatFacts = 0;
            _shownCombatKey = key;
        }

        IReadOnlyList<CombatFact> facts = observation.Facts;
        List<CombatFact> fresh = facts.Skip(_shownCombatFacts).ToList();
        foreach (CombatFact fact in fresh)
        {
            Log.Add(fact.Describe());
        }

        QueueCombatSounds(fresh);

        _shownCombatFacts = facts.Count;
        if (Log.Count > LogLines)
        {
            Log.RemoveRange(0, Log.Count - LogLines);
        }
    }

    private void QueueCombatSounds(IReadOnlyList<CombatFact> facts)
    {
        if (Set is not ModuleSet set || set.Rules is not RuleSet rules || facts.Count == 0)
        {
            return;
        }

        // Fast-forwarded auto-combat can emit dozens of facts at once; cap queued SFX per batch to avoid clipping walls.
        const int MaxCuesPerBatch = 6;
        int queued = 0;
        ActionFact? currentAction = null;
        bool checkHitPlayed = false;

        bool TryQueue(Definition? cueDef, params string[] slots)
        {
            if (queued >= MaxCuesPerBatch || cueDef is null)
            {
                return false;
            }

            foreach (string slot in slots)
            {
                if (rules.TryReference(cueDef, $"$.{slot}") is Definition sound)
                {
                    _sounds.Add(new QueuedSound(sound, set, AudioBus.Sfx));
                    queued++;
                    return true;
                }
            }

            return false;
        }

        Definition? CueFor(Dictionary<Definition, Definition> map, Definition? key) =>
            key is not null && map.TryGetValue(key, out Definition? cue) ? cue : null;

        foreach (CombatFact fact in facts)
        {
            if (queued >= MaxCuesPerBatch)
            {
                break;
            }

            switch (fact)
            {
                case ActionFact act:
                    currentAction = act;
                    checkHitPlayed = false;
                    _ = TryQueue(CueFor(rules.SpellSoundCues, act.SpellDefinition), "cast", "play")
                        || TryQueue(CueFor(rules.ItemSoundCues, act.ItemDefinition), "swing", "use", "play")
                        || TryQueue(CueFor(rules.ActionSoundCues, act.ActionDefinition), "play", "swing", "cast")
                        || TryQueue(rules.DefaultSoundCue, act.SpellDefinition is not null ? "cast" : "swing");
                    break;
                case CheckFact chk:
                    if (!chk.Result.Success)
                    {
                        _ = TryQueue(CueFor(rules.SpellSoundCues, currentAction?.SpellDefinition), "miss")
                            || TryQueue(CueFor(rules.ItemSoundCues, currentAction?.ItemDefinition), "miss")
                            || TryQueue(CueFor(rules.ActionSoundCues, currentAction?.ActionDefinition), "miss")
                            || TryQueue(rules.DefaultSoundCue, "miss");
                    }
                    else if (chk.Result.Tier.Contains("crit", StringComparison.OrdinalIgnoreCase))
                    {
                        checkHitPlayed = TryQueue(CueFor(rules.ItemSoundCues, currentAction?.ItemDefinition), "crit", "hit")
                            || TryQueue(CueFor(rules.ActionSoundCues, currentAction?.ActionDefinition), "crit", "hit")
                            || TryQueue(rules.DefaultSoundCue, "crit", "hit");
                    }
                    else
                    {
                        checkHitPlayed = TryQueue(CueFor(rules.SpellSoundCues, currentAction?.SpellDefinition), "impact", "hit")
                            || TryQueue(CueFor(rules.ItemSoundCues, currentAction?.ItemDefinition), "hit", "impact")
                            || TryQueue(CueFor(rules.ActionSoundCues, currentAction?.ActionDefinition), "hit", "impact")
                            || TryQueue(rules.DefaultSoundCue, "hit");
                    }

                    break;
                case DamageFact dmg:
                    if (!string.IsNullOrWhiteSpace(dmg.DamageType)
                        && rules.DamageTypeSoundCues.TryGetValue(dmg.DamageType.Trim(), out Definition? dmgCue))
                    {
                        _ = TryQueue(dmgCue, "impact", "hit");
                    }
                    else if (!checkHitPlayed)
                    {
                        _ = TryQueue(CueFor(rules.SpellSoundCues, currentAction?.SpellDefinition), "impact", "hit")
                            || TryQueue(CueFor(rules.ItemSoundCues, currentAction?.ItemDefinition), "hit", "impact")
                            || TryQueue(CueFor(rules.ActionSoundCues, currentAction?.ActionDefinition), "hit", "impact")
                            || TryQueue(rules.DefaultSoundCue, "hit");
                    }

                    break;
                case HealFact:
                    TryQueue(rules.DefaultSoundCue, "heal");
                    break;
                case ConditionFact cond:
                    TryQueue(CueFor(rules.ConditionSoundCues, cond.ConditionDefinition), cond.Applied ? "apply" : "end");
                    break;
                case DefeatedFact:
                    TryQueue(rules.DefaultSoundCue, "defeat");
                    break;
                case EscapedFact:
                    TryQueue(rules.DefaultSoundCue, "flee");
                    break;
                case EndFact end:
                    if (end.Winner is not null && end.Winner.Contains("party", StringComparison.OrdinalIgnoreCase))
                    {
                        TryQueue(rules.DefaultSoundCue, "victory");
                    }

                    break;
            }
        }
    }

    public void Save(IEngineContext engine, string slot)
    {
        Notes.Clear();
        LastRefusal = null;
        if (Screen is not (Screen.Play or Screen.Combat) || Runner is null)
        {
            LastRefusal = "Start a campaign before saving.";
            return;
        }

        try
        {
            // Observation reconstructs a saved live owner without advancing
            // it, ensuring the continuation written here is the current one.
            if (Screen == Screen.Combat && Runner.State.PendingCombat is not null)
            {
                Runner.Fights.ObserveCombat(DeterministicRandom.Shared);
            }

            using SaveSlots slots = new(new EngineStateStore(engine, SaveSlots.Scope));
            slots.Write(slot, SaveFile.ToJson(Runner.State, Set!));
            // Who sat where goes beside the save, so the game can be hosted again with the same people.
            using SeatSlots seats = new(engine);
            seats.Write(slot, Table?.ToJson().ToJsonString() ?? """{ "seats": [] }""");
            if (Campaign is not null)
            {
                RecordSaveSlot(new SaveSlotSummary(
                    slot,
                    Campaign.Module,
                    Campaign.Name,
                    Runner.State.Area.Name,
                    DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
                try
                {
                    SaveIndexStore.Save(engine, this);
                }
                catch (Exception ex) when (ex is PersistenceStorageException or EngineCallException)
                {
                    // Best-effort save index persistence.
                }
            }

            Notes.Add($"Saved to {SaveSlots.Location(slot)}.");
        }
        catch (Exception exception) when (exception is PersistenceStorageException or EngineCallException)
        {
            // EngineCallException: the host was started without a persistence root.
            LastRefusal = $"Can't save: {exception.Message}";
            Notes.Add(LastRefusal);
        }
    }

    public void Load(IEngineContext engine, string slot)
    {
        Notes.Clear();
        LastRefusal = null;
        byte[]? json;
        try
        {
            using SaveSlots slots = new(new EngineStateStore(engine, SaveSlots.Scope));
            json = slots.Read(slot);
        }
        catch (Exception exception) when (exception is PersistenceStorageException or EngineCallException)
        {
            LastRefusal = $"Can't read {SaveSlots.Location(slot)}: {exception.Message}";
            Notes.Add(LastRefusal);
            return;
        }

        if (json is null)
        {
            LastRefusal = $"{SaveSlots.Location(slot)} is empty.";
            Notes.Add(LastRefusal);
            return;
        }

        if (CampaignModule(json) is not (string module, string version, var identity, List<string> extensions))
        {
            LastRefusal = $"{SaveSlots.Location(slot)} isn't a campaign save.";
            Notes.Add(LastRefusal);
            return;
        }

        // The exact copy the save was made with when it is here; otherwise the campaign as it is now, and reading the save warns what changed.
        if ((library.BundleOf(module, version, identity) ?? library.NewestBundleOf(module)) is not string bundle)
        {
            LastRefusal = $"{SaveSlots.Location(slot)} was made with {module} {version}, which the product doesn't have.";
            Notes.Add(LastRefusal);
            return;
        }

        if (LoadSet(bundle, extensions, SaveFile.Modules(json)) is not ModuleSet set)
        {
            LastRefusal = Notes.Count > 0 ? string.Join(" ", Notes) : "Could not load campaign module set.";
            return;
        }

        List<ModuleDiagnostic> problems = [];
        List<ModuleDiagnostic> warnings = [];
        if (SaveFile.Read(json, SaveSlots.Location(slot), set, problems, warnings) is not CampaignState state)
        {
            Notes.AddRange(problems.Select(Describe));
            LastRefusal = string.Join(" ", Notes);
            return;
        }

        Set = set;
        CampaignBundle = bundle;
        Campaign = state.Campaign;
        Seed = state.Seed;
        Runner?.DisposeSpatial();
        Runner = new CampaignRunner(set.Rules!, state)
        {
            SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            HostFillsVoxels = true,
            DeferNavigation = true,
            VerboseFeedbackOverride = VerboseJournalPicked,
        };
        Runner.DefaultCombatControl = CombatControlMode.Manual;
        ApplyAllModuleOptions();
        Log.Clear();
        Log.Add($"Loaded {SaveSlots.Location(slot)}.");
        Log.AddRange(warnings.Select(warning => $"Warning: {Describe(warning)}"));
        SavedSeats = ReadSeats(engine, slot);
        if (Table is not null)
        {
            // Already hosting: the save's seats replace the table, and whoever is here is seated again.
            Hosting.Reseat(engine);
        }
        Screen = state.PendingCombat is null ? Screen.Play : Screen.Combat;
        _inventoryMember = null;
        _completedCombat = null;
        _completedCombatMetadata = null;
        _shownCombatFacts = 0;
        _shownCombatKey = null;
        if (Screen == Screen.Combat)
        {
            try
            {
                SyncCombat(engine);
            }
            catch (RuleFailure failure)
            {
                Notes.Add(Describe(failure.Diagnostic));
            }
        }

        if (Recorder.Active)
        {
            Recorder.MarkBranch("load", slot);
        }
        else
        {
            Recorder.StartSession(this, initialPartyJson: null, loadedFromSlot: slot);
        }
    }

    /// <summary>
    /// Shows a host's view (<see cref="GameView"/>) as this guest's screen:
    /// the same module set, loaded from this machine's bundles and library at
    /// exactly the versions the host plays, and a campaign that is never given
    /// a command. Problems become notes; the previous screen stays.
    /// </summary>
    public void ShowView(IEngineContext engine, JsonElement view)
    {
        Guest = true;
        List<ModuleDiagnostic> problems = [];
        try
        {
            string screen = view.GetProperty("screen").GetString() ?? "";
            if (view.TryGetProperty("save", out JsonElement save) && save.ValueKind == JsonValueKind.Object)
            {
                byte[] json = System.Text.Encoding.UTF8.GetBytes(save.GetRawText());
                if (ViewSet(CampaignModule(json), SaveFile.Modules(json)) is not ModuleSet set
                    || SaveFile.Read(json, "the host's view", set, problems) is not CampaignState state)
                {
                    Notes.AddRange(problems.Select(Describe));
                    return;
                }

                Set = set;
                Campaign = state.Campaign;
                Seed = state.Seed;
                Runner = new CampaignRunner(set.Rules!, state)
                {
                    VerboseFeedbackOverride = VerboseJournalPicked,
                };
                if (state.PendingCombat is not null)
                {
                    Runner.Fights.ObserveCombat(DeterministicRandom.Shared);
                }

                _completedCombat = null;
                _completedCombatMetadata = null;
                if (view.TryGetProperty("finished", out JsonElement finished) && finished.ValueKind == JsonValueKind.Object
                    && SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(finished.GetRawText()), "the host's finished fight", set, problems) is CampaignState ended
                    && new CampaignRunner(set.Rules!, ended).Fights.ObserveCombat(DeterministicRandom.Shared) is CombatObservation last)
                {
                    _completedCombat = last;
                    _completedCombatMetadata = ended.PendingCombat;
                }
            }
            else if (view.TryGetProperty("campaign", out JsonElement campaign) && campaign.ValueKind == JsonValueKind.Object)
            {
                (string, string, string, List<string>) module = (
                    campaign.GetProperty("id").GetString()!,
                    campaign.GetProperty("version").GetString()!,
                    campaign.GetProperty("identity").GetString()!,
                    campaign.GetProperty("extensions").EnumerateArray().Select(entry => entry.GetString()!).ToList());
                if (ViewSet(module, null) is not ModuleSet set)
                {
                    return;
                }

                Set = set;
                Campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single(definition => definition.Module == set.Root!.Id);
                Seed = ulong.Parse(campaign.GetProperty("seed").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                Runner = null;
                Party.Clear();
                _pendingReserves.Clear();
                LastCreationMetadata = null;
                int index = 0;
                foreach (JsonElement character in view.GetProperty("party").EnumerateArray())
                {
                    if (CharacterFile.Read(character, "the host's party", $"$.party[{index++}]", set, problems, asPlayed: true) is Character member)
                    {
                        Party.Add(member);
                    }
                }

                Notes.AddRange(problems.Select(Describe));
            }

            Screen = screen switch
            {
                "campaigntitle" => Screen.CampaignTitle,
                "party" => Screen.Party,
                "play" => Screen.Play,
                "combat" => Screen.Combat,
                _ => Screen,
            };
            Table = view.TryGetProperty("table", out JsonElement table) && table.ValueKind == JsonValueKind.Object ? PartyTable.FromJson(table) : null;
            Log.Clear();
            Log.AddRange(view.GetProperty("log").EnumerateArray().Select(line => line.GetString() ?? ""));
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or RuleFailure)
        {
            Notes.Add($"The host's view couldn't be shown: {exception.Message}");
        }
    }

    /// <summary>
    /// The module set a view is played with, reusing the loaded one when it is
    /// the same campaign at the same content. A view with a save needs every
    /// module the host plays at the same version and content: unlike loading a
    /// save, a guest never plays a view on different rules.
    /// </summary>
    private ModuleSet? ViewSet((string Id, string Version, string? Identity, List<string> Extensions)? campaign, IReadOnlyList<SavedModule>? saved)
    {
        if (campaign is not (string id, string version, var identity, List<string> extensions))
        {
            Notes.Add("The host's view doesn't name its campaign.");
            return null;
        }

        if (Set?.Root is ModuleManifest root && root.Id == id && root.Version.ToString() == version && root.Source.Identity == identity
            && Set.Extensions.Order().SequenceEqual(extensions.Order())
            && (saved is null || ModuleLoader.Differences(Set, saved) is { Unmatched.Count: 0, Extra.Count: 0 }))
        {
            Missing = null;
            return Set;
        }

        if (library.BundleOf(id, version, identity) is not string bundle)
        {
            Missing = (id, version);
            Notes.Add($"The host plays {id} {version}, which isn't installed here with the same content.");
            return null;
        }

        Missing = null;

        ModuleSet set = library.Load(bundle, extensions, saved);
        if (set.Rules is null || !set.IsValid)
        {
            Notes.AddRange(set.Diagnostics.Select(Describe));
            return null;
        }

        if (saved is not null)
        {
            (List<SavedModule> unmatched, List<ModuleManifest> extra) = ModuleLoader.Differences(set, saved);
            if (unmatched.Count + extra.Count > 0)
            {
                if (unmatched.Count > 0)
                {
                    Missing = (unmatched[0].Id, unmatched[0].Version);
                }

                List<string> differences = unmatched.Select(module => $"{module.Id} {module.Version} isn't installed here with the same content")
                    .Concat(extra.Select(manifest => $"{manifest.Id} {manifest.Version} is loaded here but the host doesn't play it"))
                    .ToList();
                Notes.Add($"The host's modules differ from this machine's: {string.Join("; ", differences)}.");
                return null;
            }
        }

        return set;
    }

    private static PartyTable? ReadSeats(IEngineContext engine, string slot)
    {
        try
        {
            using SeatSlots seats = new(engine);
            if (seats.Read(slot) is not byte[] json)
            {
                return null;
            }

            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.GetProperty("seats").GetArrayLength() == 0 ? null : PartyTable.Saved(document.RootElement);
        }
        catch (Exception exception) when (exception is PersistenceStorageException or EngineCallException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Seats only help re-host a game; a save loads without them.
            return null;
        }
    }

    /// <summary>On the combat screen after a fight has finished: returns to play.</summary>
    public void Continue()
    {
        Notes.Clear();
        LastRefusal = null;
        if (Screen != Screen.Combat)
        {
            return;
        }

        // Live combat is advanced only by a typed Core command. This button
        // acknowledges already committed facts and never makes a choice for
        // the player or consumes a future roll.
        if (Runner?.State.PendingCombat is not null)
        {
            LastRefusal = "Choose a combat action first; committed facts are already shown.";
            Notes.Add(LastRefusal);
            return;
        }

        _completedCombat = null;
        _completedCombatMetadata = null;
        Screen = Screen.Play;
    }

    public void Quit()
    {
        Notes.Clear();
        LastRefusal = null;
        Recorder.EndSession(this);
        _completedCombat = null;
        _completedCombatMetadata = null;
        _shownCombatFacts = 0;
        _shownCombatKey = null;
        _inventoryMember = null;
        _pendingVideo = null;
        _skipVideoRequested = false;
        _stopVideoRequested = false;
        SetOverlayOpen(false);
        Screen = Screen.Title;
        Runner?.DisposeSpatial();
        Runner = null;
        Set = null;
        CampaignBundle = null;
        Campaign = null;
        NewGameOptionValues.Clear();
        ReplaceParty([]);
        Log.Clear();
        TableChat.Clear();
        _sounds.Clear();
        _sceneFacts.Clear();
        RealtimeHitSeq = 0;
        RealtimeHitStopMs = 0;
        RealtimeHitMarker = false;
    }

    private ModuleSet? LoadSet(string bundle, IReadOnlyList<string> extensions, IReadOnlyList<SavedModule>? saved = null)
    {
        ModuleSet set = library.Load(bundle, extensions, saved);
        if (set.Rules is null || !set.IsValid)
        {
            Notes.AddRange(set.Diagnostics.Select(Describe));
            return null;
        }

        return set;
    }

    /// <summary>The campaign module (ID, version and identity) a save names and the extensions it added, without trusting the rest of it yet.</summary>
    private static (string Id, string Version, string? Identity, List<string> Extensions)? CampaignModule(byte[] json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("campaign", out JsonElement campaign)
                || campaign.ValueKind != JsonValueKind.String
                || campaign.GetString()!.Split(':') is not [string module, _]
                || !root.TryGetProperty("modules", out JsonElement modules)
                || modules.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (JsonElement entry in modules.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String && id.GetString() == module
                    && entry.TryGetProperty("version", out JsonElement version) && version.ValueKind == JsonValueKind.String)
                {
                    string? identity = entry.TryGetProperty("identity", out JsonElement identityJson) && identityJson.ValueKind == JsonValueKind.String
                        ? identityJson.GetString()
                        : null;
                    List<string> extensions = root.TryGetProperty("extensions", out JsonElement added) && added.ValueKind == JsonValueKind.Array
                        ? added.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.String).Select(entry => entry.GetString()!).ToList()
                        : [];
                    return (module, version.GetString()!, identity, extensions);
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Moves the party directly to an area, cell and facing without running corridor triggers (dev console).</summary>
    public bool Teleport(Definition area, int x, int y, Facing facing)
    {
        Notes.Clear();
        if (Screen != Screen.Play || Runner is null)
        {
            Notes.Add("Start a campaign before teleporting.");
            return false;
        }

        AreaMap map = Runner.Grid.PlayerMap(area);
        if (!map.Contains(x, y))
        {
            Notes.Add($"[{x}, {y}] is outside {area.Name} ({map.Width}×{map.Height}).");
            return false;
        }

        CampaignState state = Runner.State;
        state.Area = area;
        state.X = x;
        state.Y = y;
        state.Facing = facing;
        ContinuousWorldDomain.SyncOnPlace(state, area, config => new WorldPose(config.CellPoint(area, x, y), (int)facing * 90.0));
        ContinuousWorldDomain.RefreshInitialGrounded(Runner);
        state.Picture = null;
        state.ViewEvent = null;
        state.ViewedCharacter = null;
        state.PendingMenu = null;
        state.PendingCheck = null;
        state.PendingPay = null;
        state.PendingPrompt = null;
        foreach (CommandGate gate in Runner.Rules.Domains.Gates)
        {
            gate.Close(state.Domains);
        }

        Runner.SyncTactics(DeterministicRandom.Shared);
        return true;
    }

    /// <summary>Runs an authored event chain directly in the current campaign (dev console).</summary>
    public bool TriggerEvent(IEngineContext engine, Definition evt)
    {
        Notes.Clear();
        if (Screen != Screen.Play || Runner is null)
        {
            Notes.Add("Start a campaign before triggering an event.");
            return false;
        }

        try
        {
            Record(null, Runner.RunEvent(evt, DeterministicRandom.Shared));
            SyncCombat(engine);
            return true;
        }
        catch (RuleFailure failure)
        {
            Notes.Add(Describe(failure.Diagnostic));
            return false;
        }
    }

    /// <summary>Restores every party member's tracks to maximum and clears active conditions (dev console).</summary>
    public bool HealParty()
    {
        Notes.Clear();
        if (Runner is null || Rules is not RuleSet rules)
        {
            Notes.Add("Start a campaign before healing the party.");
            return false;
        }

        Evaluator evaluator = new(rules, null);
        foreach (Character member in Runner.State.Party)
        {
            Creature view = member.ToCreature();
            foreach (Definition track in rules.OfType(DefinitionTypes.Track))
            {
                if (evaluator.KnownTrackMax(view, track) is decimal max)
                {
                    member.Tracks[track.Id] = new TrackValue { Current = max, Max = view.Track(track.Id).Max };
                }
            }

            member.ActiveConditions.Clear();
        }

        return true;
    }

    private void Record(string? command, IReadOnlyList<PlayFact> facts)
    {
        bool quiet = command is not null && IsQuietCommand(command);
        if (command is not null && !quiet)
        {
            Log.Add($"> {command}");
        }

        foreach (PlayFact fact in facts)
        {
            if (fact is RefusedFact refused)
            {
                LastRefusal = refused.Reason;
            }

            if (fact is BodyMotionFact or BodyCancelledFact or ActionPhaseFact or ActionInterruptedFact or ActionDoneFact or BodyHitFact or ProjectileStoppedFact or ActionMissedFact or ScriptFxCueFact or ScriptCameraCueFact or StrikeFact)
            {
                _sceneFacts.Add(fact);
            }

            _playerMoment = _playerMoment || IsPlayersOwn(fact);

            if (fact is MediaFact { Sound: Definition sound } && Set is ModuleSet mediaSet)
            {
                _sounds.Add(new QueuedSound(sound, mediaSet, AudioBus.Sfx));
            }
            else if (fact is ScriptSoundCueFact sc && Set is ModuleSet scSet && scSet.Rules is RuleSet scRules)
            {
                Definition? scDef = scRules.Find(DefinitionTypes.SoundBank, sc.SoundId, out _)
                    ?? scRules.Find(DefinitionTypes.Asset, sc.SoundId, out _);
                if (scDef is not null)
                {
                    AudioBus scBus = sc.Bus switch
                    {
                        "ui" => AudioBus.Ui,
                        "ambient" => AudioBus.Ambient,
                        _ => AudioBus.Sfx,
                    };
                    System.Numerics.Vector3? worldPos = sc.X.HasValue && sc.Y.HasValue
                        ? new System.Numerics.Vector3((float)sc.X.Value, (float)(sc.Z ?? 0.5), (float)sc.Y.Value)
                        : null;
                    _sounds.Add(new QueuedSound(scDef, scSet, scBus, (float)sc.Volume, (float)sc.Pitch, worldPos, (float)sc.Range));
                }
            }
            else
            {
                QueuePlayFactSound(fact);
            }

            if (fact is MediaFact { ClearPicture: true })
            {
                _pendingVideo = null;
                _stopVideoRequested = true;
            }
            else if (fact is MediaFact { Picture: Definition picture } && Media.MediaOf(picture) == "video")
            {
                _pendingVideo = picture;
                _stopVideoRequested = false;
            }
            else if (fact is MediaFact { Picture: Definition nonVideoPicture })
            {
                _pendingVideo = null;
                _stopVideoRequested = true;
                if (nonVideoPicture.Type == DefinitionTypes.Vignette
                    && Set is ModuleSet vignetteSet
                    && vignetteSet.Rules is RuleSet vignetteRules)
                {
                    if (vignetteRules.TryReference(nonVideoPicture, "$.sound") is Definition vignetteSound)
                    {
                        _sounds.Add(new QueuedSound(vignetteSound, vignetteSet, AudioBus.Sfx));
                    }

                    if (vignetteRules.TryReference(nonVideoPicture, "$.music") is Definition vignetteMusic && Runner is CampaignRunner vignetteRunner)
                    {
                        vignetteRunner.State.Music = vignetteMusic;
                    }
                }
            }

            if (fact is BodyHitFact hitFact
                && Runner is CampaignRunner hitRunner
                && TacticsArea.Find(hitRunner.Rules, hitFact.Area) is TacticsArea hitSetup
                && hitSetup.Party?.Id is string partyBodyId
                && string.Equals(hitFact.ByBody, partyBodyId, StringComparison.Ordinal)
                && !string.Equals(hitFact.Struck, partyBodyId, StringComparison.Ordinal))
            {
                int hitStopMs = 0;
                bool showMarker = true;
                if (hitRunner.Rules.Find(TacticsActionTypes.TimedAction, hitFact.Source, out _) is Definition hitAction
                    && hitRunner.Rules.TimedActionFxCues.TryGetValue(hitAction, out Definition? hitCue)
                    && hitCue.Json.TryGetProperty("hit", out JsonElement hitBeat))
                {
                    if (hitBeat.TryGetProperty("hit_stop_ms", out JsonElement hsEl))
                    {
                        hitStopMs = Math.Clamp((int)Math.Round(hsEl.GetDouble()), 0, 250);
                    }

                    if (hitBeat.TryGetProperty("hit_marker", out JsonElement hmEl) && hmEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        showMarker = hmEl.GetBoolean();
                    }
                }

                if (showMarker || hitStopMs > 0)
                {
                    RealtimeHitSeq++;
                    RealtimeHitStopMs = hitStopMs;
                    RealtimeHitMarker = showMarker;
                }
            }

            // A finished fight shows on the combat screen, unless the next
            // fight it led to is already waiting there.
            if (fact is FightFact fight && Runner?.State.PendingCombat is null)
            {
                _completedCombat = fight.Ending;
                _completedCombatMetadata = fight.Combat;
                AppendCombatFacts(fight.Ending, fight.Combat);
                Screen = Screen.Combat;
            }

            // Media tags ([music ...], [sound ...], [picture ...]) and routine step/turn
            // readouts are shown by audio, scene, compass and minimap rather than prose log.
            // In default (non-verbose) journal mode, also silence low-level continuous Pose
            // diagnostics, bare periodic calendar ticks, and internal variable-change lines.
            if (fact is MediaFact or ScriptSoundCueFact or ScriptFxCueFact or ScriptCameraCueFact
                || (quiet && fact is MovedFact or TurnedFact)
                || (!VerboseJournal && (fact.TraceOnly
                    || fact is ContinuousMovedFact
                    or BehaviorStateFact
                    or ClockPeriodicFact
                    or VariableFact
                    or BodyMotionFact { VisibleToParty: false }
                    or BodyArrivedFact { VisibleToParty: false }
                    or BodyCancelledFact { VisibleToParty: false }
                    or BodyBlockedFact { VisibleToParty: false })))
            {
                continue;
            }

            // Menu options and typed prompts are rendered as interactive controls in the UI, so log only the prompt text.
            // Keep internal script refusal plumbing ("<mod>'s op <name> was refused:") out of player-facing logs unless verbose journal is on.
            Log.Add(fact switch
            {
                MenuFact menu => menu.Text,
                PromptFact promptFact => promptFact.Text,
                RustyTales.Sdk.Scripts.ScriptRefusedFact scriptRefused when !VerboseJournal => $"Can't: {scriptRefused.Reason}",
                RustyTales.Core.Domains.Systemic.StimulusDeliveredFact stim when VerboseJournal => stim.DescribeVerbose(),
                RustyTales.Core.Domains.Systemic.ConditionTransitionFact transition when VerboseJournal => transition.DescribeVerbose(),
                RustyTales.Core.Domains.Systemic.InteractionRuleFact ruleFact when VerboseJournal => ruleFact.DescribeVerbose(),
                _ => fact.Describe(),
            });
        }

        if (Log.Count > LogLines)
        {
            Log.RemoveRange(0, Log.Count - LogLines);
        }
    }

    private void QueuePlayFactSound(PlayFact fact)
    {
        if (Set is not ModuleSet set || set.Rules is not RuleSet rules)
        {
            return;
        }

        bool TryQueue(Definition? cueDef, AudioBus bus, params string[] slots)
        {
            if (cueDef is null)
            {
                return false;
            }

            foreach (string slot in slots)
            {
                if (rules.TryReference(cueDef, $"$.{slot}") is Definition sound)
                {
                    _sounds.Add(new QueuedSound(sound, set, bus));
                    return true;
                }
            }

            return false;
        }

        switch (fact)
        {
            case MovedFact or ContinuousMovedFact when Runner is CampaignRunner runner && _wading.Of(runner, fact) is Definition splash:
                _sounds.Add(new QueuedSound(splash, set, AudioBus.Sfx));
                break;
            case MovedFact:
                TryQueue(rules.DefaultSoundCue, AudioBus.Sfx, "footstep");
                break;
            case DoorFact { Opened: true }:
                TryQueue(rules.DefaultSoundCue, AudioBus.Sfx, "door");
                break;
            case EquipmentFact eq:
                _ = (rules.ItemSoundCues.TryGetValue(eq.Item, out Definition? eqCue) && TryQueue(eqCue, AudioBus.Sfx, eq.Equipped ? "equip" : "unequip"))
                    || TryQueue(rules.DefaultSoundCue, AudioBus.Sfx, eq.Equipped ? "equip" : "unequip");
                break;
            case ItemUseFact used:
                _ = (rules.ItemSoundCues.TryGetValue(used.Item, out Definition? useCue) && TryQueue(useCue, AudioBus.Sfx, "use"))
                    || TryQueue(rules.DefaultSoundCue, AudioBus.Sfx, "use");
                break;
            case SpellCastFact cast:
                _ = (rules.SpellSoundCues.TryGetValue(cast.Spell, out Definition? spellCue) && TryQueue(spellCue, AudioBus.Sfx, "cast"))
                    || TryQueue(rules.DefaultSoundCue, AudioBus.Sfx, "cast");
                break;
            case TradeFact trade:
                QueueUiSound(trade.Bought ? "buy" : "sell");
                break;
            case RefusedFact:
                QueueUiSound("refuse");
                break;
        }
    }

    private static bool IsQuietCommand(string command)
    {
        string trimmed = command.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        int sp = trimmed.IndexOf(' ');
        string verb = sp < 0 ? trimmed : trimmed[..sp];
        if (verb.Equals("forward", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("back", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("left", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("right", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("around", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("hold", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("release", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("step", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("turn", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("pitch", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("jump", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (verb.Equals("move", StringComparison.OrdinalIgnoreCase) && sp > 0)
        {
            string rest = trimmed[(sp + 1)..].TrimStart();
            int sp2 = rest.IndexOf(' ');
            string arg = sp2 < 0 ? rest : rest[..sp2];
            return ContinuousWorldDomain.IsMoveDirection(arg);
        }

        return false;
    }

    private static string Describe(ModuleDiagnostic diagnostic)
    {
        string where = string.Join(" ", new[] { diagnostic.File, diagnostic.JsonPath }.Where(part => part is not null));
        return where.Length == 0 ? $"[{diagnostic.Rule}] {diagnostic.Message}" : $"[{diagnostic.Rule}] {where}: {diagnostic.Message}";
    }
}
