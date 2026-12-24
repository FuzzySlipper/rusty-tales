using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Game;

/// <summary>
/// Controls optional heavy projection sections so the live DOM UI omits agent-only
/// text maps and local navigation unless something on screen or <c>tales.observe</c> asks for them.
/// </summary>
internal readonly record struct ProjectionOptions(
    bool IncludeTextMap = true,
    bool IncludeTextMapInContinuous = true,
    bool IncludeTerrainMap = true,
    bool IncludeLocalNav = true)
{
    public static ProjectionOptions Full => new(true, true, true, true);

    public static ProjectionOptions ForUi => new(
        IncludeTextMap: true,
        IncludeTextMapInContinuous: false,
        IncludeTerrainMap: false,
        IncludeLocalNav: false);

    public static ProjectionOptions ForObserveSections(string sections)
    {
        string[] names = sections.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0
            || names.Contains("all", StringComparer.OrdinalIgnoreCase)
            || names.Contains("summary", StringComparer.OrdinalIgnoreCase))
        {
            return Full;
        }

        bool wantMap = names.Any(n => string.Equals(n, "map", StringComparison.OrdinalIgnoreCase) || string.Equals(n, "mapFog", StringComparison.OrdinalIgnoreCase));
        bool wantTerrain = names.Any(n => string.Equals(n, "terrainMap", StringComparison.OrdinalIgnoreCase));
        bool wantLocalNav = names.Any(n => string.Equals(n, "localNav", StringComparison.OrdinalIgnoreCase));
        return new ProjectionOptions(
            IncludeTextMap: wantMap,
            IncludeTextMapInContinuous: wantMap,
            IncludeTerrainMap: wantTerrain,
            IncludeLocalNav: wantLocalNav);
    }
}

/// <summary>
/// Per-session incremental cache for <see cref="SessionProjection.Build"/> (#12128).
/// Tracks cheap structural signatures and quiet body-motion clock steps so slices that
/// cannot have changed (skins, module lists, party sheets, packs, codex, journal, text maps,
/// static domain slices, script views) are reused instead of rebuilt from scratch.
/// </summary>
internal sealed class SessionProjectionCache
{
    internal static readonly JsonArray StaticLayoutParts = new(SkinLayout.Parts.Select(part => (JsonNode)new JsonObject
    {
        ["id"] = part.Name,
        ["name"] = part.Label,
        ["min"] = part.Minimum,
        ["max"] = part.Maximum,
    }).ToArray());

    // Tracks quiet or body-motion-only real-time clock steps reported by GameSession.PassClock.
    private long _lastQuietClockStep = -1;
    private long _lastQuietClockPresentMs = -1;
    private long _effectiveGameplayClockStep;
    private decimal _effectiveGameplayElapsedDays;
    private int _effectiveLogCount;

    // Session-level cached slices
    private (ModuleSet? Set, Definition? Skin, object? ImgTarget, object? ImgMethod, object? FontTarget, object? FontMethod) _skinKey;
    private JsonNode? _skinValue;
    private bool _hasSkin;

    private ulong _skinsSig;
    private JsonArray? _skinsValue;

    private ulong _campaignsSig;
    private JsonArray? _campaignsValue;

    private (string? Activity, ulong Received, ulong Expected, string? PreviewSource, int PreviewCount, int UpdatesCount, int MessagesCount, long LibraryVersion) _modulesKey;
    private JsonObject? _modulesValue;
    private bool _hasModules;

    private (ModuleSet? Set, Definition? Campaign, ulong KeybindsSig) _controlsKey;
    private JsonObject? _controlsValue;
    private bool _hasControls;

    private (ModuleSet? Set, Definition? Campaign, ulong OptionsSig) _moduleOptionsKey;
    private JsonArray? _moduleOptionsValue;
    private bool _hasModuleOptions;

    private (Screen Screen, ModuleSet? Set, ulong StableSig, object? ImgTarget, object? ImgMethod) _stableKey;
    private JsonArray? _stableValue;
    private bool _hasStable;

    private RuleSet? _commandsRules;
    private string? _commandsValue;

    // Play-screen cached groups
    private PlayGameplayStamp _lastGameplayStamp;
    private bool _hasGameplayStamp;
    private long _gameplayEpoch;

    private (RuleSet Rules, Definition Area, bool AntiMagic, Definition? ViewEvent, string? AskSpeaker, ulong PartySig, ulong HotbarSig, ulong FormationSig, bool SharedPacks, object? ImgTarget, object? ImgMethod) _partyKey;
    private JsonArray? _partyValue;
    private bool _hasParty;

    private (RuleSet Rules, ulong InventorySig, int? OpenMember, bool SharedPacks, object? ImgTarget, object? ImgMethod) _inventoryKey;
    private JsonArray? _inventoryValue;
    private JsonObject? _packsValue;
    private bool _hasInventory;

    private (long GameplayEpoch, Definition Area, int X, int Y, Facing Facing, bool Dark, ProjectionOptions Options) _mapKey;
    private JsonObject? _lightingValue;
    private string? _mapValue;
    private JsonObject? _mapFogValue;
    private JsonObject? _terrainMapValue;
    private JsonObject? _localNavValue;
    private JsonObject? _skyValue;
    private bool _hasMap;

    private (long GameplayEpoch, bool VerboseJournal, string DateText, object? ImgTarget, object? ImgMethod) _worldUiKey;
    private JsonArray? _floorItemsValue;
    private JsonArray? _pitsValue;
    private JsonArray? _platesValue;
    private JsonArray? _menuValue;
    private JsonObject? _askValue;
    private JsonObject? _promptValue;
    private JsonArray? _interactionsValue;
    private JsonArray? _objectsValue;
    private JsonArray? _recipesValue;
    private JsonArray? _hudValue;
    private JsonArray? _campaignActionsValue;
    private JsonArray? _codexValue;
    private JsonObject? _journalValue;
    private JsonObject? _pictureValue;
    private JsonObject? _view2dValue;
    private JsonObject? _vignetteValue;
    private JsonArray? _viewOptionsValue;
    private JsonObject? _viewValue;
    private bool _hasWorldUi;

    private (RuleSet Rules, object? ImgTarget, object? ImgMethod) _panelsSliceKey;
    private JsonNode? _panelsSliceValue;
    private bool _hasPanelsSlice;

    private (long GameplayEpoch, object? ImgTarget, object? ImgMethod) _staticSlicesKey;
    private readonly Dictionary<string, JsonNode?> _staticSlices = new(StringComparer.Ordinal);
    private JsonObject? _panelIconsValue;
    private bool _panelsHaveDynamicIcon;
    private bool _hasStaticSlices;

    private (long GameplayEpoch, Definition Area, long TacticsVisualVersion, long ActiveTimerMs) _tacticsSliceKey;
    private JsonNode? _tacticsSliceValue;
    private bool _hasTacticsSlice;

    private (long GameplayEpoch, Definition Area, long ContPoseHash, long TacticsVisualVersion) _worldInteractionSliceKey;
    private JsonNode? _worldInteractionSliceValue;
    private bool _hasWorldInteractionSlice;

    private (Definition Area, long ContPoseHash) _continuousSliceKey;
    private JsonNode? _continuousSliceValue;
    private bool _hasContinuousSlice;

    private (long GameplayEpoch, Definition Area, int CellX, int CellY) _automapSliceKey;
    private JsonNode? _automapSliceValue;
    private bool _hasAutomapSlice;

    private (long GameplayEpoch, Definition Area, long ContPoseHash, long TacticsVisualVersion, bool Dark, object? ImgTarget, object? ImgMethod) _actorsKey;
    private JsonArray? _actorsValue;
    private JsonObject? _continuousMapValue;
    private bool _hasActors;

    private (long GameplayEpoch, Definition Area, long ContPoseHash, long TacticsVisualVersion, ulong HeldSig, double Fov, long ActiveActionMs, object? ImgTarget, object? ImgMethod) _cameraViewmodelKey;
    private JsonObject? _cameraValue;
    private JsonObject? _viewmodelValue;
    private bool _hasCameraViewmodel;

    // Diagnostic counters for tests verifying incremental reuse.
    internal int SkinRebuilds { get; private set; }
    internal int ModulesRebuilds { get; private set; }
    internal int PartyRebuilds { get; private set; }
    internal int InventoryRebuilds { get; private set; }
    internal int MapRebuilds { get; private set; }
    internal int WorldUiRebuilds { get; private set; }
    internal int StaticSlicesRebuilds { get; private set; }
    internal int TacticsRebuilds { get; private set; }
    internal int ActorsRebuilds { get; private set; }

    internal long LibraryVersion { get; set; }

    internal void NoteQuietClockStep(long clockStep, long presentMs)
    {
        _lastQuietClockStep = clockStep;
        _lastQuietClockPresentMs = presentMs;
    }

    internal void NoteGameplayClockStep()
    {
        _lastQuietClockStep = -1;
        _lastQuietClockPresentMs = -1;
    }

    internal void InvalidateAll()
    {
        _hasSkin = false;
        _skinsValue = null;
        _campaignsValue = null;
        _hasModules = false;
        _hasControls = false;
        _hasModuleOptions = false;
        _hasStable = false;
        _commandsRules = null;
        _hasGameplayStamp = false;
        _gameplayEpoch++;
        _hasParty = false;
        _hasInventory = false;
        _hasMap = false;
        _hasWorldUi = false;
        _hasPanelsSlice = false;
        _hasStaticSlices = false;
        _staticSlices.Clear();
        _hasTacticsSlice = false;
        _hasWorldInteractionSlice = false;
        _hasContinuousSlice = false;
        _hasAutomapSlice = false;
        _hasActors = false;
        _hasCameraViewmodel = false;
    }

    internal JsonNode? GetOrBuildSkin(
        (ModuleSet Set, Definition Skin)? activeSkin,
        Func<ModuleSet, Definition, string?> imageUrls,
        Func<ModuleSet, Definition, string?> fontUrls,
        Func<ModuleSet, Definition, JsonNode?> build)
    {
        var key = (activeSkin?.Set, activeSkin?.Skin, imageUrls.Target, (object?)imageUrls.Method, fontUrls.Target, (object?)fontUrls.Method);
        if (!_hasSkin || !Equals(_skinKey, key))
        {
            _skinKey = key;
            _skinValue = activeSkin is var (skinSet, skin) ? build(skinSet, skin) : null;
            _hasSkin = true;
            SkinRebuilds++;
        }

        return _skinValue?.DeepClone();
    }

    internal JsonArray GetOrBuildSkins(IReadOnlyList<SkinChoice> skins, Func<JsonArray> build)
    {
        ulong sig = HashSkins(skins);
        if (_skinsValue is null || _skinsSig != sig)
        {
            _skinsSig = sig;
            _skinsValue = build();
        }

        return _skinsValue.DeepClone().AsArray();
    }

    internal JsonArray GetOrBuildCampaigns(IReadOnlyList<CampaignChoice> campaigns, Func<JsonArray> build)
    {
        ulong sig = HashCampaigns(campaigns);
        if (_campaignsValue is null || _campaignsSig != sig)
        {
            _campaignsSig = sig;
            _campaignsValue = build();
        }

        return _campaignsValue.DeepClone().AsArray();
    }

    internal JsonObject GetOrBuildModules(ModuleInstaller installer, Func<JsonObject> build)
    {
        var key = (installer.Activity, installer.Received, installer.Expected, installer.PreviewSource, installer.Preview.Count, installer.Updates.Count, installer.Messages.Count, LibraryVersion);
        if (!_hasModules || !Equals(_modulesKey, key))
        {
            _modulesKey = key;
            _modulesValue = build();
            _hasModules = true;
            ModulesRebuilds++;
        }

        return _modulesValue!.DeepClone().AsObject();
    }

    internal JsonObject GetOrBuildControls(GameSession session, Func<JsonObject> build)
    {
        var key = (session.Set, session.Campaign, HashStringMap(session.Keybinds));
        if (!_hasControls || !Equals(_controlsKey, key))
        {
            _controlsKey = key;
            _controlsValue = build();
            _hasControls = true;
        }

        return _controlsValue!.DeepClone().AsObject();
    }

    internal JsonArray GetOrBuildModuleOptions(GameSession session, Func<JsonArray> build)
    {
        var key = (session.Set, session.Campaign, HashModuleOptions(session));
        if (!_hasModuleOptions || !Equals(_moduleOptionsKey, key))
        {
            _moduleOptionsKey = key;
            _moduleOptionsValue = build();
            _hasModuleOptions = true;
        }

        return _moduleOptionsValue!.DeepClone().AsArray();
    }

    internal JsonArray GetOrBuildStable(GameSession session, Func<ModuleSet, Definition, string?> imageUrls, Func<JsonArray> build)
    {
        var key = (session.Screen, session.Set, HashStable(session.Stable), imageUrls.Target, (object?)imageUrls.Method);
        if (!_hasStable || !Equals(_stableKey, key))
        {
            _stableKey = key;
            _stableValue = build();
            _hasStable = true;
        }

        return _stableValue!.DeepClone().AsArray();
    }

    internal string GetOrBuildCommands(RuleSet rules, Func<string> build)
    {
        if (!ReferenceEquals(_commandsRules, rules) || _commandsValue is null)
        {
            _commandsRules = rules;
            _commandsValue = build();
        }

        return _commandsValue;
    }

    internal long ResolveGameplayEpoch(GameSession session, CampaignRunner runner, out ulong partySig, out ulong inventorySig)
    {
        CampaignState state = runner.State;
        bool isQuietClock = state.Clock.Step == _lastQuietClockStep && state.Clock.PresentMs == _lastQuietClockPresentMs;
        if (!isQuietClock)
        {
            _effectiveGameplayClockStep = state.Clock.Step;
            _effectiveGameplayElapsedDays = state.ElapsedDays;
            _effectiveLogCount = session.Log.Count;
        }

        partySig = HashParty(state);
        inventorySig = HashPack(state.Inventory);
        ulong varsAndFeaturesSig = HashVariablesAndFeatures(state);
        ulong scriptsSig = HashScriptState(state);
        RustyTales.Kernel.Definitions.IDefinition? openGate = runner.Rules.Domains.OpenGate(state.Domains)?.Opened;
        AskFact? ask = runner.Asking.AskPrompt();
        PlayGameplayStamp stamp = new(
            runner.Rules,
            state.Area,
            state.X,
            state.Y,
            state.Facing,
            state.Commands,
            _effectiveGameplayClockStep,
            state.ElapsedSteps,
            _effectiveGameplayElapsedDays,
            state.Ended,
            state.EndedText,
            state.Transport,
            state.Picture,
            state.Music,
            state.ViewEvent,
            state.ViewedCharacter,
            state.PendingMenu,
            state.PendingPrompt,
            state.PendingCombat,
            openGate,
            ask?.Text,
            ask?.Speaker,
            runner.Choices.Options().Count,
            state.FloorItems.Count,
            partySig,
            inventorySig,
            varsAndFeaturesSig,
            scriptsSig,
            _effectiveLogCount);

        if (!_hasGameplayStamp || !Equals(_lastGameplayStamp, stamp))
        {
            _lastGameplayStamp = stamp;
            _hasGameplayStamp = true;
            _gameplayEpoch++;
        }

        return _gameplayEpoch;
    }

    internal JsonArray GetOrBuildParty(
        RuleSet rules,
        CampaignRunner runner,
        ulong partySig,
        Func<ModuleSet, Definition, string?> imageUrls,
        Func<JsonArray> build)
    {
        CampaignState state = runner.State;
        var key = (
            rules,
            state.Area,
            runner.Grid.IsAntiMagicAtParty(),
            state.ViewEvent,
            runner.Asking.AskPrompt()?.Speaker,
            partySig,
            HashHotbar(state),
            HashFormation(runner, state),
            runner.Packs.Shared,
            imageUrls.Target,
            (object?)imageUrls.Method);
        if (!_hasParty || !Equals(_partyKey, key))
        {
            _partyKey = key;
            _partyValue = build();
            _hasParty = true;
            PartyRebuilds++;
        }

        return _partyValue!.DeepClone().AsArray();
    }

    internal (JsonArray Inventory, JsonObject Packs) GetOrBuildInventoryAndPacks(
        RuleSet rules,
        ulong inventorySig,
        int? openMember,
        bool sharedPacks,
        Func<ModuleSet, Definition, string?> imageUrls,
        Func<(JsonArray Inventory, JsonObject Packs)> build)
    {
        var key = (rules, inventorySig, openMember, sharedPacks, imageUrls.Target, (object?)imageUrls.Method);
        if (!_hasInventory || !Equals(_inventoryKey, key))
        {
            _inventoryKey = key;
            (_inventoryValue, _packsValue) = build();
            _hasInventory = true;
            InventoryRebuilds++;
        }

        return (_inventoryValue!.DeepClone().AsArray(), _packsValue!.DeepClone().AsObject());
    }

    internal (JsonObject Lighting, string? Map, JsonObject? MapFog, JsonObject? TerrainMap, JsonObject? LocalNav, JsonObject? Sky) GetOrBuildMapAndLighting(
        long gameplayEpoch,
        CampaignRunner runner,
        bool isDark,
        ProjectionOptions options,
        Func<(JsonObject Lighting, string? Map, JsonObject? MapFog, JsonObject? TerrainMap, JsonObject? LocalNav, JsonObject? Sky)> build)
    {
        CampaignState state = runner.State;
        var key = (gameplayEpoch, state.Area, state.X, state.Y, state.Facing, isDark, options);
        if (!_hasMap || !Equals(_mapKey, key))
        {
            _mapKey = key;
            (_lightingValue, _mapValue, _mapFogValue, _terrainMapValue, _localNavValue, _skyValue) = build();
            _hasMap = true;
            MapRebuilds++;
        }

        return (
            _lightingValue!.DeepClone().AsObject(),
            _mapValue,
            _mapFogValue?.DeepClone().AsObject(),
            _terrainMapValue?.DeepClone().AsObject(),
            _localNavValue?.DeepClone().AsObject(),
            _skyValue?.DeepClone().AsObject());
    }

    internal WorldUiBundle GetOrBuildWorldUi(
        long gameplayEpoch,
        bool verboseJournal,
        string formattedDate,
        Func<ModuleSet, Definition, string?> imageUrls,
        Func<WorldUiBundle> build)
    {
        var key = (gameplayEpoch, verboseJournal, formattedDate, imageUrls.Target, (object?)imageUrls.Method);
        if (!_hasWorldUi || !Equals(_worldUiKey, key))
        {
            _worldUiKey = key;
            WorldUiBundle built = build();
            _floorItemsValue = built.FloorItems;
            _pitsValue = built.Pits;
            _platesValue = built.Plates;
            _menuValue = built.Menu;
            _askValue = built.Ask;
            _promptValue = built.Prompt;
            _interactionsValue = built.Interactions;
            _objectsValue = built.Objects;
            _recipesValue = built.Recipes;
            _hudValue = built.Hud;
            _campaignActionsValue = built.CampaignActions;
            _codexValue = built.Codex;
            _journalValue = built.Journal;
            _pictureValue = built.Picture;
            _view2dValue = built.View2d;
            _vignetteValue = built.Vignette;
            _viewOptionsValue = built.ViewOptions;
            _viewValue = built.View;
            _hasWorldUi = true;
            WorldUiRebuilds++;
        }

        return new WorldUiBundle(
            _floorItemsValue!.DeepClone().AsArray(),
            _pitsValue!.DeepClone().AsArray(),
            _platesValue!.DeepClone().AsArray(),
            _menuValue!.DeepClone().AsArray(),
            _askValue?.DeepClone().AsObject(),
            _promptValue?.DeepClone().AsObject(),
            _interactionsValue!.DeepClone().AsArray(),
            _objectsValue!.DeepClone().AsArray(),
            _recipesValue?.DeepClone().AsArray(),
            _hudValue!.DeepClone().AsArray(),
            _campaignActionsValue!.DeepClone().AsArray(),
            _codexValue!.DeepClone().AsArray(),
            _journalValue!.DeepClone().AsObject(),
            _pictureValue?.DeepClone().AsObject(),
            _view2dValue?.DeepClone().AsObject(),
            _vignetteValue?.DeepClone().AsObject(),
            _viewOptionsValue!.DeepClone().AsArray(),
            _viewValue?.DeepClone().AsObject());
    }

    internal JsonNode? GetOrBuildPanelsSlice(
        RuleSet rules,
        Func<ModuleSet, Definition, string?> imageUrls,
        Func<JsonNode?> build)
    {
        var key = (rules, imageUrls.Target, (object?)imageUrls.Method);
        if (!_hasPanelsSlice || !Equals(_panelsSliceKey, key))
        {
            _panelsSliceKey = key;
            _panelsSliceValue = build();
            _hasPanelsSlice = true;
        }

        return _panelsSliceValue?.DeepClone();
    }

    internal (Dictionary<string, JsonNode?> Slices, JsonObject? PanelIcons, bool PanelsHaveDynamicIcon) GetOrBuildStaticDomainSlices(
        long gameplayEpoch,
        Func<ModuleSet, Definition, string?> imageUrls,
        Func<(Dictionary<string, JsonNode?> Slices, JsonObject? PanelIcons, bool PanelsHaveDynamicIcon)> build)
    {
        var key = (gameplayEpoch, imageUrls.Target, (object?)imageUrls.Method);
        if (!_hasStaticSlices || !Equals(_staticSlicesKey, key))
        {
            _staticSlicesKey = key;
            (Dictionary<string, JsonNode?> built, JsonObject? panelIcons, bool hasDynamicIcon) = build();
            _staticSlices.Clear();
            foreach (KeyValuePair<string, JsonNode?> kv in built)
            {
                _staticSlices[kv.Key] = kv.Value;
            }

            _panelIconsValue = panelIcons;
            _panelsHaveDynamicIcon = hasDynamicIcon;
            _hasStaticSlices = true;
            StaticSlicesRebuilds++;
        }

        Dictionary<string, JsonNode?> copy = new(_staticSlices.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonNode?> kv in _staticSlices)
        {
            copy[kv.Key] = kv.Value?.DeepClone();
        }

        return (copy, _panelIconsValue?.DeepClone().AsObject(), _panelsHaveDynamicIcon);
    }

    internal JsonNode? GetOrBuildTacticsSlice(
        long gameplayEpoch,
        Definition area,
        long tacticsVisualVersion,
        long activeTimerMs,
        Func<JsonNode?> build)
    {
        var key = (gameplayEpoch, area, tacticsVisualVersion, activeTimerMs);
        if (!_hasTacticsSlice || !Equals(_tacticsSliceKey, key))
        {
            _tacticsSliceKey = key;
            _tacticsSliceValue = build();
            _hasTacticsSlice = true;
            TacticsRebuilds++;
        }

        return _tacticsSliceValue?.DeepClone();
    }

    internal JsonNode? GetOrBuildWorldInteractionSlice(
        long gameplayEpoch,
        Definition area,
        long contPoseHash,
        long tacticsVisualVersion,
        Func<JsonNode?> build)
    {
        var key = (gameplayEpoch, area, contPoseHash, tacticsVisualVersion);
        if (!_hasWorldInteractionSlice || !Equals(_worldInteractionSliceKey, key))
        {
            _worldInteractionSliceKey = key;
            _worldInteractionSliceValue = build();
            _hasWorldInteractionSlice = true;
        }

        return _worldInteractionSliceValue?.DeepClone();
    }

    internal JsonNode? GetOrBuildContinuousSlice(
        Definition area,
        long contPoseHash,
        Func<JsonNode?> build)
    {
        var key = (area, contPoseHash);
        if (!_hasContinuousSlice || !Equals(_continuousSliceKey, key))
        {
            _continuousSliceKey = key;
            _continuousSliceValue = build();
            _hasContinuousSlice = true;
        }

        return _continuousSliceValue?.DeepClone();
    }

    internal JsonNode? GetOrBuildAutomapSlice(
        long gameplayEpoch,
        Definition area,
        int cellX,
        int cellY,
        Func<JsonNode?> build)
    {
        var key = (gameplayEpoch, area, cellX, cellY);
        if (!_hasAutomapSlice || !Equals(_automapSliceKey, key))
        {
            _automapSliceKey = key;
            _automapSliceValue = build();
            _hasAutomapSlice = true;
        }

        return _automapSliceValue?.DeepClone();
    }

    internal (JsonArray Actors, JsonObject? ContinuousMap) GetOrBuildActorsAndContinuousMap(
        long gameplayEpoch,
        Definition area,
        long contPoseHash,
        long tacticsVisualVersion,
        bool isDark,
        Func<ModuleSet, Definition, string?> imageUrls,
        Func<(JsonArray Actors, JsonObject? ContinuousMap)> build)
    {
        var key = (gameplayEpoch, area, contPoseHash, tacticsVisualVersion, isDark, imageUrls.Target, (object?)imageUrls.Method);
        if (!_hasActors || !Equals(_actorsKey, key))
        {
            _actorsKey = key;
            (_actorsValue, _continuousMapValue) = build();
            _hasActors = true;
            ActorsRebuilds++;
        }

        return (_actorsValue!.DeepClone().AsArray(), _continuousMapValue?.DeepClone().AsObject());
    }

    internal (JsonObject Camera, JsonObject? Viewmodel) GetOrBuildCameraAndViewmodel(
        long gameplayEpoch,
        Definition area,
        long contPoseHash,
        long tacticsVisualVersion,
        IReadOnlyCollection<string> heldInputs,
        double fov,
        long activeActionMs,
        Func<ModuleSet, Definition, string?> imageUrls,
        Func<(JsonObject Camera, JsonObject? Viewmodel)> build)
    {
        var key = (gameplayEpoch, area, contPoseHash, tacticsVisualVersion, HashStrings(heldInputs), fov, activeActionMs, imageUrls.Target, (object?)imageUrls.Method);
        if (!_hasCameraViewmodel || !Equals(_cameraViewmodelKey, key))
        {
            _cameraViewmodelKey = key;
            (_cameraValue, _viewmodelValue) = build();
            _hasCameraViewmodel = true;
        }

        return (_cameraValue!.DeepClone().AsObject(), _viewmodelValue?.DeepClone().AsObject());
    }

    internal static long HashContinuousPose(ContinuousPoseState? pose)
    {
        if (pose is null || !pose.Active)
        {
            return 0;
        }

        unchecked
        {
            long h = 17;
            h = (h * 31) + BitConverter.DoubleToInt64Bits(pose.X);
            h = (h * 31) + BitConverter.DoubleToInt64Bits(pose.Y);
            h = (h * 31) + BitConverter.DoubleToInt64Bits(pose.Z);
            h = (h * 31) + BitConverter.DoubleToInt64Bits(pose.Yaw);
            h = (h * 31) + BitConverter.DoubleToInt64Bits(pose.Pitch);
            h = (h * 31) + (pose.Grounded ? 1 : 0);
            h = (h * 31) + (pose.Flying ? 2 : 0);
            h = (h * 31) + (pose.SurfaceId?.GetHashCode(StringComparison.Ordinal) ?? 0);
            h = (h * 31) + (pose.MovementMode?.GetHashCode(StringComparison.Ordinal) ?? 0);
            return h;
        }
    }

    internal static long HashTactics(TacticsState? tacticsState, Definition area, long presentMs)
    {
        if (tacticsState is null)
        {
            return 0;
        }

        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)tacticsState.VisualVersion);
        h = Mix(h, (ulong)tacticsState.Fallen.Count);
        h = Mix(h, (ulong)tacticsState.Projectiles.Count);
        if (tacticsState.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
        {
            h = Mix(h, (ulong)bodies.Count);
            foreach (TacticalBody body in bodies.Values)
            {
                h = MixStr(h, body.Id);
                h = Mix(h, (ulong)body.X);
                h = Mix(h, (ulong)body.Y);
                h = Mix(h, (ulong)body.Facing);
                h = Mix(h, body.Provoked ? 1UL : 0UL);
                if (body.HasWorldPose)
                {
                    h = Mix(h, (ulong)BitConverter.DoubleToInt64Bits(body.WorldX!.Value));
                    h = Mix(h, (ulong)BitConverter.DoubleToInt64Bits(body.WorldY!.Value));
                    h = Mix(h, (ulong)BitConverter.DoubleToInt64Bits(body.WorldZ!.Value));
                    h = Mix(h, (ulong)BitConverter.DoubleToInt64Bits(body.Yaw ?? 0.0));
                }

                if (body.Motion is BodyMotion m)
                {
                    h = MixStr(h, m.Kind);
                    h = Mix(h, (ulong)m.X);
                    h = Mix(h, (ulong)m.Y);
                    h = Mix(h, (ulong)m.Facing);
                    h = Mix(h, (ulong)m.StartMs);
                    h = Mix(h, (ulong)m.EndMs);
                }

                h = Mix(h, (ulong)body.Actors.Count);
                foreach (KeyValuePair<string, ActorState> actor in body.Actors)
                {
                    h = MixStr(h, actor.Key);
                    h = Mix(h, (ulong)actor.Value.ReadyMs);
                    h = Mix(h, actor.Value.ReadyMs > presentMs ? 1UL : 0UL);
                    h = Mix(h, (ulong)(actor.Value.LastHitMs ?? -1L));
                    h = Mix(h, (ulong)actor.Value.Cooldowns.Count);
                    foreach (KeyValuePair<string, long> cooldown in actor.Value.Cooldowns)
                    {
                        h = MixStr(h, cooldown.Key);
                        h = Mix(h, (ulong)cooldown.Value);
                        h = Mix(h, cooldown.Value > presentMs ? 1UL : 0UL);
                    }

                    if (actor.Value.Action is RunningAction a)
                    {
                        h = MixStr(h, a.Action);
                        h = Mix(h, (ulong)a.Phase);
                        h = Mix(h, (ulong)a.PhaseStartMs);
                        h = Mix(h, (ulong)a.EndMs);
                    }
                }
            }
        }

        return unchecked((long)h);
    }

    internal static long ActiveTacticalTimerMs(TacticsState? tactics, Definition area, long presentMs)
    {
        if (tactics is null || !tactics.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
        {
            return 0;
        }

        foreach (TacticalBody body in bodies.Values)
        {
            foreach (ActorState actor in body.Actors.Values)
            {
                if (actor.Action is not null || actor.ReadyMs > presentMs)
                {
                    return presentMs;
                }

                if (actor.Cooldowns.Count > 0)
                {
                    foreach (long readyAt in actor.Cooldowns.Values)
                    {
                        if (readyAt > presentMs)
                        {
                            return presentMs;
                        }
                    }
                }
            }
        }

        return 0;
    }

    internal sealed record WorldUiBundle(
        JsonArray FloorItems,
        JsonArray Pits,
        JsonArray Plates,
        JsonArray Menu,
        JsonObject? Ask,
        JsonObject? Prompt,
        JsonArray Interactions,
        JsonArray Objects,
        JsonArray? Recipes,
        JsonArray Hud,
        JsonArray CampaignActions,
        JsonArray Codex,
        JsonObject Journal,
        JsonObject? Picture,
        JsonObject? View2d,
        JsonObject? Vignette,
        JsonArray ViewOptions,
        JsonObject? View);

    private readonly record struct PlayGameplayStamp(
        RuleSet Rules,
        Definition Area,
        int X,
        int Y,
        Facing Facing,
        int Commands,
        long EffectiveClockStep,
        long ElapsedSteps,
        decimal ElapsedDays,
        bool Ended,
        string? EndedText,
        Definition? Transport,
        Definition? Picture,
        Definition? Music,
        Definition? ViewEvent,
        Character? ViewedCharacter,
        Definition? PendingMenu,
        Definition? PendingPrompt,
        object? PendingCombat,
        RustyTales.Kernel.Definitions.IDefinition? OpenGate,
        string? AskText,
        string? AskSpeaker,
        int MenuCount,
        int FloorItemCount,
        ulong PartySig,
        ulong InventorySig,
        ulong VarsAndFeaturesSig,
        ulong ScriptsSig,
        int LogCount);

    private static ulong Mix(ulong h, ulong v)
    {
        unchecked
        {
            h ^= v;
            h *= 1099511628211UL;
            return h;
        }
    }

    private static ulong MixStr(ulong h, string? s) =>
        Mix(h, s is null ? 0UL : (ulong)(uint)s.GetHashCode(StringComparison.Ordinal));

    private static ulong MixDec(ulong h, decimal d)
    {
        int[] bits = decimal.GetBits(d);
        h = Mix(h, (ulong)(uint)bits[0]);
        h = Mix(h, (ulong)(uint)bits[1]);
        h = Mix(h, (ulong)(uint)bits[2]);
        return Mix(h, (ulong)(uint)bits[3]);
    }

    private static ulong HashSkins(IReadOnlyList<SkinChoice> skins)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)skins.Count);
        foreach (SkinChoice s in skins)
        {
            h = MixStr(h, s.Id);
            h = MixStr(h, s.Name);
        }

        return h;
    }

    private static ulong HashCampaigns(IReadOnlyList<CampaignChoice> campaigns)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)campaigns.Count);
        foreach (CampaignChoice c in campaigns)
        {
            h = MixStr(h, c.Bundle);
            h = MixStr(h, c.Id);
            h = MixStr(h, c.Identity);
            h = Mix(h, (ulong)c.Extensions.Count);
        }

        return h;
    }

    private static ulong HashStringMap(IReadOnlyDictionary<string, string> map)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)map.Count);
        foreach (KeyValuePair<string, string> kv in map)
        {
            h = MixStr(h, kv.Key);
            h = MixStr(h, kv.Value);
        }

        return h;
    }

    private static ulong HashStrings(IReadOnlyCollection<string> items)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)items.Count);
        foreach (string s in items)
        {
            h = MixStr(h, s);
        }

        return h;
    }

    private static ulong HashModuleOptions(GameSession session)
    {
        ulong h = 14695981039346656037UL;
        IReadOnlyList<ResolvedModuleOption> opts = session.ResolvedModuleOptions();
        h = Mix(h, (ulong)opts.Count);
        foreach (ResolvedModuleOption entry in opts)
        {
            h = MixStr(h, entry.QualifiedId);
            Value val = session.CurrentOptionValue(entry);
            h = Mix(h, (ulong)val.Type);
            h = val.Type switch
            {
                ExprType.Boolean => Mix(h, val.Boolean ? 1UL : 0UL),
                ExprType.Number => MixDec(h, val.Number),
                _ => MixStr(h, val.Text),
            };
        }

        return h;
    }

    private static ulong HashStable(IReadOnlyList<StableEntry> stable)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)stable.Count);
        foreach (StableEntry e in stable)
        {
            h = MixStr(h, e.Id);
            h = MixStr(h, e.Name);
            h = Mix(h, (ulong)e.Level);
            h = Mix(h, e.Active ? 1UL : 0UL);
            h = MixStr(h, e.PortraitId);
        }

        return h;
    }

    private static ulong HashParty(CampaignState state)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)state.Party.Count);
        foreach (Character c in state.Party)
        {
            h = MixStr(h, c.Id);
            h = MixStr(h, c.Name);
            h = Mix(h, (ulong)c.Level);
            h = MixDec(h, c.Experience);
            h = MixStr(h, c.Portrait?.QualifiedId);
            h = Mix(h, c.UsesFormerClasses ? 1UL : 0UL);
            h = Mix(h, (ulong)c.Attributes.Count);
            foreach (KeyValuePair<string, decimal> a in c.Attributes)
            {
                h = MixStr(h, a.Key);
                h = MixDec(h, a.Value);
            }

            h = Mix(h, (ulong)c.Tracks.Count);
            foreach (KeyValuePair<string, TrackValue> t in c.Tracks)
            {
                h = MixStr(h, t.Key);
                if (t.Value.Current is decimal cur) h = MixDec(h, cur);
                if (t.Value.Max is decimal max) h = MixDec(h, max);
            }

            h = Mix(h, (ulong)c.Pools.Count);
            foreach (KeyValuePair<string, ResourcePoolValue> p in c.Pools)
            {
                h = MixStr(h, p.Key);
                h = MixDec(h, p.Value.Current);
                h = MixDec(h, p.Value.Max);
            }

            h = Mix(h, (ulong)c.Conditions.Count);
            foreach (Definition cond in c.Conditions)
            {
                h = MixStr(h, cond.QualifiedId);
            }

            foreach (ItemCopy eq in c.Equipment.Copies)
            {
                h = MixItemCopy(h, eq);
            }

            h = Mix(h, HashPack(c.Pack));
            h = Mix(h, (ulong)c.Spells.Count);
            foreach (Definition spell in c.Spells)
            {
                h = MixStr(h, spell.QualifiedId);
            }

            h = Mix(h, (ulong)c.Memorised.Count);
            foreach (Definition memorised in c.Memorised)
            {
                h = MixStr(h, memorised.QualifiedId);
            }

            if (c.Prepared is null)
            {
                h = Mix(h, 0UL);
            }
            else
            {
                h = Mix(h, 1UL);
                h = Mix(h, (ulong)c.Prepared.Count);
                foreach (Definition prepared in c.Prepared)
                {
                    h = MixStr(h, prepared.QualifiedId);
                }
            }

            foreach (Definition f in c.Features)
            {
                h = MixStr(h, f.QualifiedId);
            }
            h = Mix(h, (ulong)c.SkillAllocations.Count);
            foreach (KeyValuePair<string, SkillAllocation> alloc in c.SkillAllocations)
            {
                h = MixStr(h, alloc.Key);
                h = MixDec(h, alloc.Value.Profession);
                h = MixDec(h, alloc.Value.Personal);
            }

            h = Mix(h, (ulong)c.Tags.Count);
            foreach (string tag in c.Tags)
            {
                h = MixStr(h, tag);
            }
            h = Mix(h, (ulong)c.Balances.Count);
            foreach (KeyValuePair<string, decimal> b in c.Balances)
            {
                h = MixStr(h, b.Key);
                h = MixDec(h, b.Value);
            }
        }

        return h;
    }

    private static ulong HashPack(Pack pack)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)pack.Count);
        h = Mix(h, (ulong)pack.CopyCells.Count);
        foreach (ItemCopy? cell in pack.CopyCells)
        {
            h = cell is null ? Mix(h, 0UL) : MixItemCopy(h, cell);
        }

        return h;
    }

    private static ulong MixItemCopy(ulong h, ItemCopy copy)
    {
        h = MixStr(h, copy.Item.QualifiedId);
        h = MixStr(h, copy.DisplayName);
        h = MixStr(h, copy.CustomName ?? "");
        h = MixStr(h, copy.CustomUnknownName ?? "");
        h = MixStr(h, copy.CustomCost?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "");
        h = MixStr(h, copy.CustomWeight?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "");
        h = Mix(h, copy.Identified ? 1UL : 0UL);
        h = Mix(h, copy.Cursed ? 2UL : 0UL);
        h = Mix(h, (ulong)(copy.Charges ?? -1));
        h = Mix(h, (ulong)copy.Count);
        h = Mix(h, (ulong)(copy.Level ?? -1));
        h = Mix(h, (ulong)copy.Props.Count);
        foreach ((string k, Value v) in copy.Props)
        {
            h = MixStr(h, k);
            h = MixStr(h, v.ToString());
        }

        if (copy.InscribedSpells is not null)
        {
            h = Mix(h, (ulong)copy.InscribedSpells.Count);
            foreach (string spell in copy.InscribedSpells)
            {
                h = MixStr(h, spell);
            }
        }

        return h;
    }

    private static ulong HashHotbar(CampaignState state)
    {
        if (HotbarDomain.Find(state.Domains) is not HotbarState hotbar)
        {
            return 0;
        }

        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)hotbar.QuickSpells.Count);
        foreach (KeyValuePair<string, string> kv in hotbar.QuickSpells)
        {
            h = MixStr(h, kv.Key);
            h = MixStr(h, kv.Value);
        }

        h = Mix(h, (ulong)hotbar.ActiveSlots.Count);
        foreach (KeyValuePair<string, string> kv in hotbar.ActiveSlots)
        {
            h = MixStr(h, kv.Key);
            h = MixStr(h, kv.Value);
        }

        return h;
    }

    private static ulong HashFormation(CampaignRunner runner, CampaignState state)
    {
        ulong h = 14695981039346656037UL;
        foreach (Character c in state.Party)
        {
            h = Mix(h, (ulong)(runner.FormationRow(c) ?? -1));
        }

        return h;
    }

    private static ulong HashVariablesAndFeatures(CampaignState state)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)state.Variables.Count);
        foreach (KeyValuePair<string, Value> kv in state.Variables)
        {
            h = MixStr(h, kv.Key);
            h = kv.Value.Type switch
            {
                ExprType.Boolean => Mix(h, kv.Value.Boolean ? 1UL : 0UL),
                ExprType.Number => MixDec(h, kv.Value.Number),
                _ => MixStr(h, kv.Value.Text),
            };
        }

        h = Mix(h, (ulong)state.AreaVariables.Count);
        h = Mix(h, (ulong)state.OpenedDoors.Count);
        h = Mix(h, (ulong)state.FoundSecrets.Count);
        h = Mix(h, (ulong)state.FoundIllusions.Count);
        h = Mix(h, (ulong)state.PressedTriggers.Count);
        h = Mix(h, (ulong)state.OpenedCells.Count);
        h = Mix(h, (ulong)state.ClosedCells.Count);
        h = Mix(h, (ulong)state.TileOverrides.Count);
        h = Mix(h, (ulong)state.Features.ObjectStates.Count);
        h = Mix(h, state.Features.PresentationRevision);
        h = Mix(h, (ulong)state.Values.CampaignMaps.Count);
        h = Mix(h, (ulong)state.Values.CampaignBitsets.Count);
        return h;
    }

    private static ulong HashScriptState(CampaignState state)
    {
        if (state.Domains.Find(ScriptsSection.Instance) is not ScriptState scripts)
        {
            return 0;
        }

        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)scripts.Modules.Count);
        foreach (KeyValuePair<string, ModuleScriptState> mod in scripts.Modules)
        {
            h = MixStr(h, mod.Key);
            h = Mix(h, (ulong)mod.Value.Fields.Count);
            h = Mix(h, (ulong)mod.Value.Timers.Count);
            h = Mix(h, (ulong)mod.Value.CharacterValues.Count);
            foreach (KeyValuePair<string, JsonElement> field in mod.Value.Fields)
            {
                h = MixStr(h, field.Key);
                h = Mix(h, (ulong)field.Value.ValueKind);
                switch (field.Value.ValueKind)
                {
                    case JsonValueKind.Number:
                        h = Mix(h, (ulong)BitConverter.DoubleToInt64Bits(field.Value.GetDouble()));
                        break;
                    case JsonValueKind.True:
                        h = Mix(h, 1UL);
                        break;
                    case JsonValueKind.False:
                        h = Mix(h, 0UL);
                        break;
                    case JsonValueKind.String:
                        h = MixStr(h, field.Value.GetString());
                        break;
                    case JsonValueKind.Array:
                        h = Mix(h, (ulong)field.Value.GetArrayLength());
                        break;
                }
            }
        }

        return h;
    }
}
