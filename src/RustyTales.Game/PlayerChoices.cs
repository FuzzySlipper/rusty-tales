using Rusty.Engine;
using Rusty.Engine.Options;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Game;

/// <summary>
/// What Tales puts on the Engine's options menu, and the player's choices from
/// it. The Engine keeps them for the install, with its own (sound levels,
/// interface size, keys, the picture). The session holds the values play reads:
/// <see cref="Follow"/> gives it what the player chose, and <see cref="Keep"/>
/// gives the Engine what a command changed.
/// </summary>
internal sealed class PlayerChoices(IEngineContext engine, GameSession session) : IDisposable
{
    /// <summary>The menu's tab for what modules declare; the page names it.</summary>
    public const string ModulesTab = "modules";

    /// <summary>The choice that leaves a thing to the campaign.</summary>
    private const string Campaigns = "campaign";

    private const string LayoutGroup = "Layout";
    private const float LayoutStep = 0.01f;

    /// <summary>The Engine's names for the buses the volume command names.</summary>
    private static readonly Dictionary<string, string> VolumeOptions = new(StringComparer.Ordinal)
    {
        ["music"] = "musicVolume",
        ["sound"] = "effectsVolume",
        ["ambient"] = "ambienceVolume",
        ["ui"] = "interfaceVolume",
    };

    private static readonly PlayerOptionPart[] AlwaysThere =
    [
        PlayerOptionPart.InterfaceSize, PlayerOptionPart.Music, PlayerOptionPart.Effects, PlayerOptionPart.Ambience, PlayerOptionPart.InterfaceSounds,
    ];

    /// <summary>What the options were made for; others are made when it changes.</summary>
    private readonly record struct Offer(ModuleSet? Set, Definition? Campaign, IReadOnlyList<SkinChoice> Skins, Definition? Skin, bool Fps);

    private Offer? made;
    private PlayerOptions? options;
    private ulong revision;
    private ToggleOption verboseJournal = null!;
    private ChoiceOption<string> skin = null!;
    private ChoiceOption<string> voxelDebris = null!;
    private ChoiceOption<string>? movement;
    private readonly Dictionary<string, RangeOption> layout = new(StringComparer.Ordinal);
    private readonly List<(ResolvedModuleOption Entry, PlayerOption Option)> modules = [];

    /// <summary>What the player chose about looking round.</summary>
    public PlayerLookReadout Look { get; private set; }

    public PlayerControlKeys Keys { get; } = new(engine, session);

    /// <summary>Puts the options of what is open now on the menu, and gives the session what the player chose since the last call; whether anything is other than before.</summary>
    public bool Follow()
    {
        bool changed = false;
        // A picked skin changes what the layout starts as, so the options are made again after one.
        for (int round = 0; round < 2; round++)
        {
            Offer offer = new(session.Set, session.Campaign, session.Skins, session.ActiveSkin?.Skin, PlayerControlKeys.IsFps(session));
            bool other = made != offer;
            if (other)
            {
                Make(offer);
            }

            ulong now = options!.Revision;
            if (!other && now == revision)
            {
                break;
            }

            revision = now;
            changed = true;
            Take(other);
        }

        return Keys.Follow(revision) || changed;
    }

    /// <summary>Gives the Engine what a command changed in the session.</summary>
    public void Keep()
    {
        if (options is null)
        {
            return;
        }

        Put(verboseJournal, session.VerboseJournalPicked is bool verbose ? (verbose ? "on" : "off") : null);
        Put(skin, session.PickedSkin?.Choice.Id);
        if (movement is not null)
        {
            Put(movement, session.MovementModePicked);
        }

        foreach ((string part, RangeOption option) in layout)
        {
            Put(option, session.LayoutPicked is { } picked && picked.TryGetValue(part, out double value) ? Text((decimal)value) : null);
        }

        foreach ((ResolvedModuleOption entry, PlayerOption option) in modules)
        {
            Put(option, session.ModuleOptionValues.ContainsKey(entry.QualifiedId) ? Text(session.CurrentOptionValue(entry)) : null);
        }
    }

    /// <summary>Sets a bus's level, from 0 to 1, as the menu's Sound tab does; false with why not.</summary>
    public bool TrySetVolume(string bus, float volume, out string refusal)
    {
        if (!VolumeOptions.TryGetValue(bus, out string? option))
        {
            refusal = $"'{bus}' isn't a volume; they are {string.Join(", ", VolumeOptions.Keys)}.";
            return false;
        }

        if (!(volume is >= 0 and <= 1))
        {
            refusal = $"A volume is from 0 to 1, not {volume}.";
            return false;
        }

        return TryChange(option, Text((decimal)(volume * Percent)), out refusal);
    }

    /// <summary>Sets the interface scale, 1 being the look's own, as the menu's Interface size does; false with why not.</summary>
    public bool TrySetInterfaceScale(double scale, out string refusal) =>
        TryChange("interfaceSize", Text((decimal)(scale * Percent)), out refusal);

    public void Dispose()
    {
        options?.Dispose();
        Keys.Dispose();
    }

    private const int Percent = 100;

    private bool TryChange(string option, string value, out string refusal)
    {
        refusal = "There are no options yet.";
        return options is not null && options.TryChange(option, value, out refusal);
    }

    private void Make(Offer offer)
    {
        options?.Dispose();
        made = offer;
        layout.Clear();
        modules.Clear();
        verboseJournal = new ToggleOption("verboseJournal", "Diagnostic log in the journal", session.CampaignVerboseJournal)
        {
            Description = "Shows continuous movement, calendar ticks and what changes inside, too.",
        };
        skin = new ChoiceOption<string>("skin", "Skin", Campaigns,
            [(Campaigns, "The campaign's own"), .. offer.Skins.Select(choice => (choice.Id, choice.Name))])
        {
            Group = "Appearance",
        };
        voxelDebris = new ChoiceOption<string>("voxelDebris", "Voxel debris", "normal",
            ("off", "Off"), ("low", "Low"), ("normal", "Normal"), ("high", "High"))
        {
            Tab = "video",
            Group = "Effects",
            Description = "How many broken voxel cubes fly off and bounce when walls, barrels or furniture break.",
        };
        movement = offer.Campaign is null
            ? null
            : new ChoiceOption<string>("movementMode", "Movement in 3D areas", Campaigns,
                (Campaigns, "The campaign's own"), ("free", "Smooth"), ("step", "In steps"))
            {
                Tab = "controls",
                Group = "Movement",
                Description = "In steps moves a stride and turns by a fixed angle at a time.",
            };
        Dictionary<string, double> start = SkinLayout.Over(session.SkinLayoutValues());
        foreach (SkinLayoutPart part in SkinLayout.Parts)
        {
            layout.Add(part.Name, new RangeOption($"layout.{part.Name}", part.Label, (float)part.Minimum, (float)part.Maximum, LayoutStep, (float)start[part.Name])
            {
                Group = LayoutGroup,
                Description = $"{part.Description}.",
            });
        }

        foreach (ResolvedModuleOption entry in session.ResolvedModuleOptions())
        {
            modules.Add((entry, OptionOf(entry)));
        }

        options = new PlayerOptions(engine,
            [verboseJournal, skin, voxelDebris, .. movement is null ? Array.Empty<PlayerOption>() : [movement], .. layout.Values, .. modules.Select(module => module.Option)]);
        foreach (PlayerOptionPart part in AlwaysThere)
        {
            options.Use(part);
        }

        if (offer.Fps && session.Runner is { } runner)
        {
            options.Use(PlayerOptionPart.MouseLook);
            options.Use(PlayerOptionPart.FieldOfView, ContinuousAreaConfig.ResolveFov(runner.State.Area, runner.State.Campaign));
        }
    }

    private static PlayerOption OptionOf(ResolvedModuleOption entry)
    {
        ModuleOption option = entry.Option;
        string description = option.Description ?? "";
        return option.Kind switch
        {
            ModuleOption.ToggleKind => new ToggleOption(entry.QualifiedId, option.Label, option.Default.Boolean)
            {
                Tab = ModulesTab, Group = entry.ModuleTitle, Description = description,
            },
            ModuleOption.RangeKind => new RangeOption(entry.QualifiedId, option.Label, (float)(option.Min ?? 0), (float)(option.Max ?? 1), (float)(option.Step ?? 0), (float)option.Default.Number)
            {
                Tab = ModulesTab, Group = entry.ModuleTitle, Description = description,
            },
            _ => new ChoiceOption<string>(entry.QualifiedId, option.Label, option.Default.Text, [.. (option.Choices ?? []).Select(choice => (choice.Value, choice.Label))])
            {
                Tab = ModulesTab, Group = entry.ModuleTitle, Description = description,
            },
        };
    }

    /// <summary>The setters clear the notes, so what was there is put back with what each had to say.</summary>
    private void Take(bool opened)
    {
        List<string> notes = [.. session.Notes];
        void Set(bool differs, Action set)
        {
            if (!differs)
            {
                return;
            }

            set();
            notes.AddRange(session.Notes);
        }

        PlayerOptions from = options!;
        bool? verbose = from.IsChosen(verboseJournal) ? from.Get(verboseJournal) : null;
        Set(verbose != session.VerboseJournalPicked, () => session.SetVerboseJournal(verbose));
        string? picked = from.Get(skin) is var id && id == Campaigns ? null : id;
        Set(picked != session.PickedSkin?.Choice.Id, () => session.PickSkin(picked));
        ApplyVoxelDebris(from.Get(voxelDebris));
        if (movement is not null)
        {
            string? mode = from.Get(movement) is var chosen && chosen == Campaigns ? null : chosen;
            Set(mode != session.MovementModePicked, () => session.SetMovementMode(mode));
        }

        Dictionary<string, double> parts = layout.Where(part => from.IsChosen(part.Value))
            .ToDictionary(part => part.Key, part => (double)(decimal)from.Get(part.Value));
        Set(!parts.OrderBy(part => part.Key).SequenceEqual((session.LayoutPicked ?? []).OrderBy(part => part.Key)),
            () => session.SetLayout(parts.Count > 0 ? parts : null));
        foreach ((ResolvedModuleOption entry, PlayerOption option) in modules)
        {
            Value? value = from.IsChosen(option) ? Read(from, option) : null;
            Set((value ?? entry.Option.Default) != session.CurrentOptionValue(entry), () => session.TakeModuleOption(entry, value, runCommand: !opened));
        }

        Look = from.Look;
        session.FieldOfViewOverride = Look.FieldOfViewDegrees > 0 ? Look.FieldOfViewDegrees : null;
        session.Notes.Clear();
        session.Notes.AddRange(notes);
    }

    private void ApplyVoxelDebris(string preset)
    {
        VoxelDebrisSettings settings = preset switch
        {
            "off" => new VoxelDebrisSettings(0f, 0u),
            "low" => new VoxelDebrisSettings(0.5f, 1_500u),
            "high" => new VoxelDebrisSettings(1.5f, 8_192u),
            _ => VoxelDebrisSettings.Default,
        };
        engine.Voxel.ConfigureDebris(settings);
    }

    private static Value Read(PlayerOptions from, PlayerOption option) => option switch
    {
        ToggleOption toggle => Value.Of(from.Get(toggle)),
        RangeOption range => Value.Of((decimal)from.Get(range)),
        ChoiceOption<string> choice => Value.Of(from.Get(choice)),
        _ => throw new InvalidOperationException($"No module option is a {option.GetType().Name}."),
    };

    private void Put(PlayerOption option, string? value)
    {
        if (value is null)
        {
            if (options!.IsChosen(option))
            {
                options.Reset(option);
            }
        }
        else if (!options!.TryChange(option.Name, value, out string refusal))
        {
            session.Notes.Add(refusal);
        }
    }

    private static string Text(Value value) => value.Type switch
    {
        ExprType.Boolean => value.Boolean ? "on" : "off",
        ExprType.Number => Text(value.Number),
        _ => value.Text,
    };

    private static string Text(decimal value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
