using Rusty.Engine;
using Rusty.Engine.Input;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;

namespace RustyTales.Game;

/// <summary>
/// The keys of play on the Engine's options menu: the standard controls the way
/// of playing now has, less what the campaign hides, with its extra ones. The
/// page hears the keys, since the player also types there, and follows
/// <see cref="Shown"/>.
/// </summary>
internal sealed class PlayerControlKeys(IEngineContext engine, GameSession session) : IDisposable
{
    /// <summary>The ways of playing a control is for.</summary>
    [Flags]
    private enum When
    {
        All = 1,
        Fps = 2,
        NotFps = 4,

        /// <summary>A continuous area without mouselook.</summary>
        Free = 8,
        Grid = 16,
        RealTime = 32,
        RealTimeGrid = 64,
        Party = 128,
        Squad = 256,
    }

    /// <summary>A control as the page needs it: what it does and the keys it has, by the page's names.</summary>
    /// <param name="Hold">The input it holds in a continuous area.</param>
    /// <param name="Grid">The command it is on a grid map.</param>
    /// <param name="PageOwns">Whether the page answers its keys on a grid map, rather than the Game's own key intents.</param>
    internal sealed record Shown(string Id, IReadOnlyList<string> Keys, string Key, string? Hold, string? Grid, string? Command, bool Extra, bool PageOwns);

    private sealed record Control(
        string Id,
        string Group,
        string Label,
        When When,
        ActionControl First,
        ActionControl Second = default,
        bool SecondOnlyOnGrid = false,
        string? Hold = null,
        string? Grid = null,
        string? Command = null,
        string Description = "",
        bool Extra = false);

    private readonly record struct Way(Definition? Campaign, bool InPlay, bool Continuous, bool Fps, bool RealTime, bool Party, bool Companions);

    private static readonly Control[] Standard =
    [
        // Movement
        new("move_forward", "Movement", "Move forward", When.All, KeyboardControl.KeyW, Second: KeyboardControl.ArrowUp, Hold: "forward", Grid: "forward"),
        new("move_back", "Movement", "Move backward", When.All, KeyboardControl.KeyS, Second: KeyboardControl.ArrowDown, Hold: "back", Grid: "back"),
        new("strafe_left", "Movement", "Strafe / Move left", When.All, KeyboardControl.KeyA, Second: KeyboardControl.ArrowLeft, SecondOnlyOnGrid: true, Hold: "strafe_left", Grid: "left"),
        new("strafe_right", "Movement", "Strafe / Move right", When.All, KeyboardControl.KeyD, Second: KeyboardControl.ArrowRight, SecondOnlyOnGrid: true, Hold: "strafe_right", Grid: "right"),
        new("turn_left", "Movement", "Turn left", When.Free, KeyboardControl.KeyQ, Second: KeyboardControl.ArrowLeft, Hold: "turn_left"),
        new("turn_right", "Movement", "Turn right", When.Free, KeyboardControl.KeyE, Second: KeyboardControl.ArrowRight, Hold: "turn_right"),
        new("turn_around", "Movement", "Turn around", When.Grid, KeyboardControl.KeyX, Grid: "around"),
        new("look_up", "Movement", "Look up", When.Free, KeyboardControl.PageUp, Hold: "look_up"),
        new("look_down", "Movement", "Look down", When.Free, KeyboardControl.PageDown, Hold: "look_down"),
        new("sprint", "Movement", "Sprint (hold)", When.Fps, KeyboardControl.ShiftLeft, Second: KeyboardControl.ShiftRight, Hold: "sprint"),
        new("jump", "Movement", "Jump", When.Fps | When.Free, KeyboardControl.Space, Hold: "jump"),
        new("fly_up", "Movement", "Fly up", When.Free, KeyboardControl.KeyR, Hold: "fly_up"),
        new("fly_down", "Movement", "Fly down", When.Free, KeyboardControl.KeyF, Hold: "fly_down"),

        // Actions
        new("interact", "Actions", "Interact / Use", When.Fps, KeyboardControl.KeyE, Command: "use"),
        new("primary_action", "Actions", "Primary fire / attack", When.Fps, PointerButton.Primary, Second: KeyboardControl.ControlLeft, Description: "A mouse button counts while the mouse looks round."),
        new("mouselook", "Actions", "Look with the mouse", When.Fps, KeyboardControl.KeyM, Description: "Takes the mouse for looking round, or gives it back. Esc gives it back too."),
        new("look", "Actions", "Look / Examine", When.Grid, KeyboardControl.KeyL, Grid: "look"),
        new("pause_clock", "Actions", "Pause / Resume clock", When.RealTimeGrid, KeyboardControl.Space),
        new("superhot_toggle", "Actions", "Toggle Superhot mode", When.Fps | When.RealTime, KeyboardControl.KeyP, Command: "superhot toggle", Description: "Time advances only while acting or holding Pass Time."),
        new("pass_time", "Actions", "Pass time (hold)", When.Fps, KeyboardControl.KeyT, Hold: "pass_time"),
        new("cycle_member", "Actions", "Next party member", When.Party, KeyboardControl.Tab),

        // Squad
        new("lead_1", "Squad", "Take point: Member 1", When.Squad, KeyboardControl.F1, Command: "lead 1"),
        new("lead_2", "Squad", "Take point: Member 2", When.Squad, KeyboardControl.F2, Command: "lead 2"),
        new("lead_3", "Squad", "Take point: Member 3", When.Squad, KeyboardControl.F3, Command: "lead 3"),
        new("lead_4", "Squad", "Take point: Member 4", When.Squad, KeyboardControl.F4, Command: "lead 4"),
        new("squad_follow", "Squad", "Squad: Follow formation", When.Squad, KeyboardControl.KeyZ, Command: "squad follow"),
        new("squad_hold", "Squad", "Squad: Hold position", When.Squad, KeyboardControl.KeyX, Command: "squad hold"),
        new("squad_engage", "Squad", "Squad: Engage hostiles", When.Squad, KeyboardControl.KeyC, Command: "squad engage"),
        new("squad_focus", "Squad", "Squad: Focus crosshair target", When.Squad, KeyboardControl.KeyV, Command: "squad focus"),

        // Interface
        new("inventory", "Interface", "Inventory / Pack", When.All, KeyboardControl.KeyI),
        new("spellbook", "Interface", "Spellbook", When.NotFps, KeyboardControl.KeyB),
        new("character_sheet", "Interface", "Character sheet", When.NotFps, KeyboardControl.KeyC),
        new("map", "Interface", "Automap", When.NotFps, KeyboardControl.KeyM),
        new("workbench", "Interface", "Authoring Workbench", When.All, KeyboardControl.F9),
    ];

    /// <summary>The keys the project file gives the Game's own intents.</summary>
    private static readonly Dictionary<string, string[]> IntentKeys = new(StringComparer.Ordinal)
    {
        ["move_forward"] = ["KeyW", "ArrowUp"],
        ["move_back"] = ["KeyS", "ArrowDown"],
        ["strafe_left"] = ["KeyA", "ArrowLeft"],
        ["strafe_right"] = ["KeyD", "ArrowRight"],
        ["turn_around"] = ["KeyX"],
        ["look"] = ["KeyL"],
        ["inventory"] = ["KeyI"],
    };

    private const char Line = '\n';
    private const string ControllerPrefix = "button-";

    private Way? way;
    private ulong revision;
    private List<Control> offered = [];
    private List<InputAction> actions = [];
    private PlayerControls? controls;

    /// <summary>The controls of the way of playing now, with the player's keys.</summary>
    public IReadOnlyList<Shown> Now { get; private set; } = [];

    public static bool IsFps(GameSession session) =>
        session.Runner is CampaignRunner runner
        && ContinuousAreaConfig.IsContinuous(runner.State.Area)
        && ContinuousAreaConfig.ResolveControls(runner.State.Area, runner.State.Campaign) == "fps";

    /// <summary>Takes the player's keys for the way of playing now; whether anything is other than before.</summary>
    public bool Follow(ulong optionsRevision)
    {
        Way now = WayOf(session);
        if (way != now)
        {
            way = now;
            Offer(now);
        }
        else if (revision == optionsRevision)
        {
            return false;
        }

        revision = optionsRevision;
        // The page hears the keys, so there is no input to take here; the labels follow the player's keys with it.
        controls!.Consume([]);
        Dictionary<string, string[]> keys = new(StringComparer.Ordinal);
        foreach (PlayerActionEntry entry in controls.All.Span)
        {
            keys[entry.Name] = [.. entry.Controls.Split(Line, StringSplitOptions.RemoveEmptyEntries)
                .Where(name => !name.StartsWith(ControllerPrefix, StringComparison.Ordinal)).Select(PageName)];
        }

        Now = [.. offered.Zip(actions, (control, action) => new Shown(
            control.Id, keys[control.Id], controls.Label(action, onController: false), control.Hold, control.Grid, control.Command, control.Extra,
            !IntentKeys.TryGetValue(control.Id, out string[]? own)
                || !own.Take(SecondIsOffered(control, now) ? own.Length : 1).ToHashSet().SetEquals(keys[control.Id])))];
        return true;
    }

    /// <summary>
    /// Whether the page, not the Game's own key intent, answers a control's keys. Exactly one of the two does. A control
    /// the campaign hides keeps its intent, unless one of its keys is for another control.
    /// </summary>
    public bool PageOwns(string control) => Now.FirstOrDefault(shown => shown.Id == control)?.PageOwns
        ?? Now.Any(shown => shown.Keys.Intersect(IntentKeys[control]).Any());

    /// <summary>Gives a control one key by the page's name for it, or none for an empty one; false with why not.</summary>
    public bool TryBind(string control, string key, out string refusal)
    {
        if (controls is null || Now.FirstOrDefault(shown => shown.Id == control) is not Shown shown)
        {
            refusal = $"'{control}' isn't a control here; they are {string.Join(", ", Now.Select(item => item.Id))}.";
            return false;
        }

        if (key.Length > 0)
        {
            return controls.TryBind(control, EngineName(key), PlayerBindingClash.Take, out refusal);
        }

        refusal = "";
        return shown.Keys.All(held => controls.TryUnbind(control, EngineName(held), out _));
    }

    /// <summary>Gives a control, or every one, the keys it starts with.</summary>
    public void Reset(string? control)
    {
        if (control is null)
        {
            controls?.ResetAllKeys();
        }
        else if (actions.Any(action => action.Name == control))
        {
            // What has its keys by now goes back too: it can't without.
            controls!.TryResetKeys(control, out _, others: true);
        }
    }

    public void Dispose() => controls?.Dispose();

    private void Offer(Way now)
    {
        controls?.Dispose();
        ResolvedControlsConfig config = session.ResolvedControls();
        bool hideAll = config.Hide.Contains("*");
        offered = [.. Standard.Where(control => config.Show.Contains(control.Id)
            || (!hideAll && !config.Hide.Contains(control.Id) && IsFor(control.When, now)))];
        offered.AddRange(config.Extra.Select(extra => new Control(
            extra.Id, extra.Category, extra.Label, When.All, KeyOf(extra.DefaultKey),
            Hold: extra.HoldInput, Command: extra.Command, Description: extra.Description ?? "", Extra: true)));
        actions = [.. offered.Select(control => new InputAction(control.Id, control.Label, control.First)
        {
            SecondKey = SecondIsOffered(control, now) ? control.Second : default,
            Group = control.Group,
        })];
        controls = new PlayerControls(engine, [.. actions]);
    }

    private static bool SecondIsOffered(Control control, Way now) => !(control.SecondOnlyOnGrid && now.Continuous);

    private static Way WayOf(GameSession session)
    {
        if (session.Runner is not CampaignRunner runner || session.Screen is not (Screen.Play or Screen.Combat))
        {
            return new Way(session.Campaign, false, false, false, false, false, false);
        }

        bool continuous = ContinuousAreaConfig.IsContinuous(runner.State.Area);
        return new Way(
            session.Campaign,
            InPlay: true,
            continuous,
            IsFps(session),
            RealTime: runner.GetClockStatus().Mode is "real_time" or "superhot",
            Party: runner.State.Party.Count > 1,
            Companions: TacticsArea.Find(runner.Rules, runner.State.Area.QualifiedId)?.Companions?.Enabled == true);
    }

    private static bool IsFor(When when, Way now)
    {
        // The title shows what most campaigns have, without the ones only some ways of playing do.
        When holds = !now.InPlay
            ? When.All | When.Grid | When.NotFps | When.RealTime
            : When.All
            | (now.Fps ? When.Fps : When.NotFps)
            | (now.Continuous && !now.Fps ? When.Free : 0)
            | (now.Continuous ? 0 : When.Grid)
            | (now.RealTime ? When.RealTime : 0)
            | (now.RealTime && !now.Continuous ? When.RealTimeGrid : 0)
            | (now.Party && !now.Fps ? When.Party : 0)
            | (now.Party && (now.Fps || now.Companions) ? When.Squad : 0);
        return (when & holds) != 0;
    }

    private static ActionControl KeyOf(string pageName) => Enum.TryParse(pageName, out KeyboardControl key) ? key : default(ActionControl);

    /// <summary><c>key-w</c> is <c>KeyW</c>.</summary>
    private static string PageName(string engineName) =>
        string.Concat(engineName.Split('-').Select(word => char.ToUpperInvariant(word[0]) + word[1..]));

    /// <summary><c>KeyW</c> is <c>key-w</c>, and <c>F1</c> is <c>f1</c>.</summary>
    private static string EngineName(string pageName) => string.Concat(pageName.Select((letter, at) =>
        at > 0 && char.IsLower(pageName[at - 1]) && !char.IsLower(letter) ? $"-{char.ToLowerInvariant(letter)}" : $"{char.ToLowerInvariant(letter)}"));
}
