using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Rules;

/// <summary>
/// Every definition of a loaded module set, with references resolved and
/// expressions checked. Built by <see cref="RuleSetBuilder"/>.
/// </summary>
public sealed class RuleSet : IDefinitionLookup
{
    private Definition? _firstCombat;
    private bool _soughtCombat;
    private TypeIndex? _byType;

    private sealed record TypeIndex(int Count, Dictionary<string, Definition[]> Types);

    internal RuleSet()
    {
        ModuleRules = this;
    }

    /// <summary>The domains registered when these rules were built: their definition types, state sections, commands and the rest.</summary>
    public DomainRegistry Domains { get; internal set; } = null!;

    /// <summary>The loaded modules' scripts, bound to <see cref="Domains"/>.</summary>
    public ScriptSet Scripts { get; internal set; } = null!;

    IDefinition? IDefinitionLookup.Find(string type, string qualifiedId)
    {
        int colon = qualifiedId.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && ByKey.TryGetValue((type, qualifiedId[..colon], qualifiedId[(colon + 1)..]), out Definition? found) ? found : null;
    }

    IReadOnlyList<IDefinition> IDefinitionLookup.OfType(string type) => OfTypeNamed(type);

    IDefinition IDefinitionLookup.Reference(IDefinition from, string localPath) => Reference((Definition)from, localPath);

    IDefinition? IDefinitionLookup.TryReferenceValue(IDefinition from, string localPath) =>
        ValueReferences.TryGetValue(((Definition)from, localPath), out Definition? target) ? target : null;

    ScriptSet? IDefinitionLookup.Scripts => Scripts;

    /// <summary>The modules these rules were built from.</summary>
    internal IReadOnlyList<Kernel.Modules.LoadedModule> Modules { get; set; } = [];

    /// <summary>
    /// The rules the module set loaded, before a campaign added the areas it
    /// generated; these rules themselves when nothing was added.
    /// </summary>
    public RuleSet ModuleRules { get; private set; }

    /// <summary>
    /// The module rules with <paramref name="added"/> (a campaign's generated
    /// areas) checked and indexed beside their definitions. The module
    /// definitions are the same objects, so anything holding one still finds it.
    /// </summary>
    /// <exception cref="RuleFailure">An added definition fails a check; the diagnostic is the first problem.</exception>
    public RuleSet With(IReadOnlyList<Definition> added)
    {
        if (added.Count == 0)
        {
            return ModuleRules;
        }

        List<Kernel.Modules.ModuleDiagnostic> diagnostics = [];
        RuleSet rules = RuleSetBuilder.Build(ModuleRules.Modules, [.. ModuleRules.Definitions, .. added], diagnostics, Domains, readFiles: false, seedAssetsFrom: ModuleRules);
        if (diagnostics.Count > 0)
        {
            throw new RuleFailure(diagnostics[0]);
        }

        rules.ModuleRules = ModuleRules;
        rules.Scripts = ModuleRules.Scripts;
        Core.Domains.BehaviorAttachmentChecks.Check(rules, added, diagnostics);
        if (diagnostics.Count > 0)
        {
            throw new RuleFailure(diagnostics[0]);
        }

        foreach ((Definition definition, Characters.Character character) in ModuleRules.Prototypes)
        {
            rules.Prototypes[definition] = character;
        }

        Characters.CharacterDefinitions.Check(rules, added, diagnostics);
        return diagnostics.Count == 0 ? rules : throw new RuleFailure(diagnostics[0]);
    }

    /// <summary>The tactics read for each area asked about (null for an area without any), by qualified area ID.</summary>
    internal System.Collections.Concurrent.ConcurrentDictionary<string, Core.Domains.Tactics.TacticsArea?> TacticsAreas { get; } = new(StringComparer.Ordinal);

    /// <summary>The compiled interaction rules, once something asks for them (<see cref="Core.Domains.Systemic.InteractionEngine.RulesOf"/>).</summary>
    internal List<Core.Domains.Systemic.CompiledInteractionRule>? InteractionRules { get; set; }

    /// <summary>Definitions in module load order, then file order.</summary>
    public List<Definition> Definitions { get; } = [];

    /// <summary>Attributes and derived values by ID.</summary>
    public Dictionary<string, Stat> Stats { get; } = [];

    /// <summary>Stat names every creature has, whatever the ruleset defines.</summary>
    public static IReadOnlyDictionary<string, ExprType> BuiltInStats { get; } = new Dictionary<string, ExprType>
    {
        ["id"] = ExprType.Text,
        ["level"] = ExprType.Number,
        ["class"] = ExprType.Text,
        ["race"] = ExprType.Text,
        ["classes"] = ExprType.Number,
        ["former_level"] = ExprType.Number,
        ["row"] = ExprType.Number,
        ["depth"] = ExprType.Number,
        ["group"] = ExprType.Number,
        ["age"] = ExprType.Number,
        ["dead"] = ExprType.Boolean,
        ["equipped_weight"] = ExprType.Number,
        ["pack_weight"] = ExprType.Number,
        ["currency_weight"] = ExprType.Number,
        ["carried_weight"] = ExprType.Number,
    };

    /// <summary>Campaign variables by ID.</summary>
    public Dictionary<string, Definition> Variables { get; } = [];

    /// <summary>Declared per-copy item state by ID (<c>item_state</c>); expressions read each as item.state.&lt;id&gt;.</summary>
    public Dictionary<string, Definition> ItemStates { get; } = [];

    /// <summary>Area-scoped variables by ID. Their values are kept once per campaign area.</summary>
    public Dictionary<string, Definition> AreaVariables { get; } = [];

    /// <summary>Tracks by ID. Expressions read each as &lt;id&gt; (current) and max_&lt;id&gt;.</summary>
    public Dictionary<string, Definition> Tracks { get; } = [];

    /// <summary>Named currencies declared by the ruleset. An empty map means the ruleset has no money.</summary>
    public Dictionary<string, Definition> Currencies { get; } = [];

    /// <summary>The sprite (or cube_object) asset each character, class, or body is drawn with, from figure definitions.</summary>
    public Dictionary<Definition, Definition> Figures { get; } = [];

    /// <summary>Optional cube-object figure binding (asset, optional surface_set, optional material remap, and scale) for bodies, characters, or classes drawn as a <c>.cubeobject</c>.</summary>
    public Dictionary<Definition, CubeObjectFigureBinding> CubeObjectFigures { get; } = [];

    /// <summary>Optional per-character/class/body combat or world sprite animation sequence overrides declared on <c>figure.animations</c>.</summary>
    public Dictionary<Definition, IReadOnlyDictionary<string, RustyTales.Sdk.Presentation.SheetAnimationClip>> FigureAnimations { get; } = [];

    /// <summary>Optional unidentified sprite asset for characters before their group is identified.</summary>
    public Dictionary<Definition, Definition> UnknownFigures { get; } = [];

    /// <summary>The wardrobe choices each item puts on its wearer's figure, from item figures' wears.</summary>
    public Dictionary<Definition, IReadOnlyDictionary<string, string>> Wears { get; } = [];

    /// <summary>Each item's icon, from its figure's "icon": the picture inventories draw it with.</summary>
    public Dictionary<Definition, Definition> ItemIcons { get; } = [];

    /// <summary>Each spell's icon, from its figure's "icon".</summary>
    public Dictionary<Definition, Definition> SpellIcons { get; } = [];

    /// <summary>Each condition's icon, from its figure's "icon".</summary>
    public Dictionary<Definition, Definition> ConditionIcons { get; } = [];

    /// <summary>Each combat action's icon, from its figure's "icon".</summary>
    public Dictionary<Definition, Definition> ActionIcons { get; } = [];

    /// <summary>Each track's icon, from its figure's "icon".</summary>
    public Dictionary<Definition, Definition> TrackIcons { get; } = [];

    /// <summary>Each currency's icon, from its figure's "icon".</summary>
    public Dictionary<Definition, Definition> CurrencyIcons { get; } = [];

    /// <summary>Each event's map/journal marker icon, from its figure's "icon".</summary>
    public Dictionary<Definition, Definition> EventIcons { get; } = [];

    /// <summary>One socket-mounted attachment declared on an item figure.</summary>
    public sealed record ItemAttachmentBinding(string Socket, Definition Attachment, Definition? FxOverride);

    /// <summary>Each item's decoupled socket attachments, from its figure's "attachment" or "attachments".</summary>
    public Dictionary<Definition, IReadOnlyList<ItemAttachmentBinding>> ItemAttachments { get; } = [];

    /// <summary>Each item's first-person viewmodel figure definition, from its figure's "viewmodel" (overrides any viewmodel on the item itself).</summary>
    public Dictionary<Definition, Definition> ItemViewmodels { get; } = [];

    /// <summary>Item world-mesh bindings from item figures (item definition -> (mesh asset, uniform scale)).</summary>
    public Dictionary<Definition, (Definition MeshAsset, float Scale)> ItemWorldMeshes { get; } = [];

    /// <summary>The definition carrying the item's first-person viewmodel (its item figure's "viewmodel" if bound, otherwise the item itself if it declares "viewmodel").</summary>
    public Definition? ViewmodelSourceOf(Definition item) =>
        ItemViewmodels.TryGetValue(item, out Definition? figure)
            ? figure
            : item.Json.TryGetProperty("viewmodel", out _) ? item : null;

    internal Dictionary<Definition, Characters.Character> Prototypes { get; } = [];

    /// <summary>The sprite each combat field's terrain key is drawn with, by combat definition and key.</summary>
    public Dictionary<(Definition Combat, char Key), Definition> TerrainFigures { get; } = [];

    /// <summary>Optional per-character/class uniform scale multiplier applied in CombatScene (<c>figure.combat_scale</c>).</summary>
    public Dictionary<Definition, float> FigureCombatScales { get; } = [];

    /// <summary>The icon asset each character or class is listed with, from figure definitions that give one.</summary>
    public Dictionary<Definition, Definition> Icons { get; } = [];

    /// <summary>Optional unidentified icon asset for characters before their group is identified.</summary>
    public Dictionary<Definition, Definition> UnknownIcons { get; } = [];

    /// <summary>Optional default portrait asset declared on a class or character figure.</summary>
    public Dictionary<Definition, Definition> FigurePortraits { get; } = [];

    /// <summary>Optional state/condition portrait variant maps declared on a class or character figure.</summary>
    public Dictionary<Definition, IReadOnlyDictionary<string, Definition>> FigurePortraitStates { get; } = [];

    /// <summary>Optional wardrobe-synced portrait override maps declared on a class figure.</summary>
    public Dictionary<Definition, IReadOnlyDictionary<string, Definition>> FigureWardrobePortraits { get; } = [];

    /// <summary>Sound cue definitions bound to ruleset actions.</summary>
    public Dictionary<Definition, Definition> ActionSoundCues { get; } = [];

    /// <summary>Sound cue definitions bound to ruleset spells.</summary>
    public Dictionary<Definition, Definition> SpellSoundCues { get; } = [];

    /// <summary>Sound cue definitions bound to ruleset items.</summary>
    public Dictionary<Definition, Definition> ItemSoundCues { get; } = [];

    /// <summary>Sound cue definitions bound to normalized lowercase damage type tags.</summary>
    public Dictionary<string, Definition> DamageTypeSoundCues { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Sound cue definitions bound to ruleset conditions.</summary>
    public Dictionary<Definition, Definition> ConditionSoundCues { get; } = [];

    /// <summary>Optional module-set fallback sound cue definition (<c>defaults: true</c>).</summary>
    public Definition? DefaultSoundCue { get; internal set; }

    /// <summary>Combat FX cue definitions bound to ruleset actions.</summary>
    public Dictionary<Definition, Definition> ActionFxCues { get; } = [];

    /// <summary>The fx_cue binding phase beats to each real-time timed action.</summary>
    public Dictionary<Definition, Definition> TimedActionFxCues { get; } = [];

    /// <summary>Combat FX cue definitions bound to ruleset spells.</summary>
    public Dictionary<Definition, Definition> SpellFxCues { get; } = [];

    /// <summary>Combat FX cue definitions bound to ruleset items.</summary>
    public Dictionary<Definition, Definition> ItemFxCues { get; } = [];

    /// <summary>Combat FX cue definitions bound to normalized lowercase damage type tags.</summary>
    public Dictionary<string, Definition> DamageTypeFxCues { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Combat FX cue definitions bound to ruleset conditions (auras &amp; apply impacts).</summary>
    public Dictionary<Definition, Definition> ConditionFxCues { get; } = [];

    /// <summary>Optional module-set fallback combat FX cue definition (<c>defaults: true</c>).</summary>
    public Definition? DefaultFxCue { get; internal set; }

    /// <summary>Checked, reusable combat policies keyed by their module definition.</summary>
    public Dictionary<Definition, CombatBehaviorProfile> CombatBehaviors { get; } = [];

    /// <summary>Each asset's image size in pixels, read when its PNG was checked.</summary>
    public Dictionary<Definition, (int Width, int Height)> ImageSizes { get; } = [];

    /// <summary>
    /// The decoded pixels of the images an area reads as data (a terrain's
    /// height and ground maps), read with the module's files: a host may not
    /// be able to read its modules once they are loaded.
    /// </summary>
    public Dictionary<Definition, Kernel.Modules.PngRgba> MapImages { get; } = [];

    /// <summary>
    /// Decoded <c>.cubeobject</c> small-cube voxel models loaded alongside module files,
    /// keyed by asset definition so both Core collision and Presentation rendering share them without runtime I/O.
    /// </summary>
    public Dictionary<Definition, Campaigns.CubeObjectData> CubeObjects { get; } = [];

    /// <summary>
    /// Decoded <c>PRMESH02</c> binary place meshes loaded alongside module files,
    /// keyed by <c>(area, jsonPath)</c> so both Core collision and Presentation rendering share them without runtime I/O.
    /// </summary>
    public Dictionary<(Definition Area, string Path), Domains.PlaceMeshBinary> PlaceMeshes { get; } = [];

    /// <summary>
    /// Parsed spatial streaming sector manifests (<c>place_mesh.sectors_manifest</c> or <c>area.sectors</c>),
    /// keyed by area definition so renderers and prefab/actor streamers share one parsed index without eagerly decoding sector binaries.
    /// </summary>
    public Dictionary<Definition, Domains.SectorManifest> SectorManifests { get; } = [];

    /// <summary>
    /// Directory-backed module sources retained for on-demand streaming of paged terrain grids and sector files when no live <c>ModuleSet</c> bundle is passed.
    /// </summary>
    public Dictionary<string, Kernel.Modules.ModuleSource> ModuleSources { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Decoded file-backed tilemap layer grids (<c>tilemap.layers_file</c>) loaded alongside module files,
    /// keyed by <c>(owner, jsonPath)</c> so <see cref="With"/> preserves them without re-reading disk.
    /// </summary>
    public Dictionary<(Definition Owner, string Path), List<IReadOnlyList<string>>> TilemapLayerFiles { get; } = [];

    /// <summary>
    /// The still image or sheet that represents a picture-slot <paramref name="asset"/>
    /// where video or animated vignettes cannot play (portraits, icons, backdrops, skins, or after a cutscene).
    /// Returns <paramref name="asset"/> itself for images and sheets, the vignette's <c>fallback</c>
    /// or first layer asset for vignettes, the video's <c>fallback</c> still when it declares one,
    /// or null for a video without a fallback.
    /// </summary>
    public Definition? PictureStill(Definition asset)
    {
        if (asset.Type == DefinitionTypes.Vignette)
        {
            if (References.TryGetValue((asset, "$.fallback"), out Definition? vignetteFallback))
            {
                return PictureStill(vignetteFallback);
            }

            if (References.TryGetValue((asset, "$.layers[0].asset"), out Definition? firstLayer))
            {
                return PictureStill(firstLayer);
            }

            if (References.TryGetValue((asset, "$.beats[0].layers[0].asset"), out Definition? firstBeatLayer))
            {
                return PictureStill(firstBeatLayer);
            }

            if (References.TryGetValue((asset, "$.beats[0].picture"), out Definition? firstBeatPicture))
            {
                return PictureStill(firstBeatPicture);
            }

            return null;
        }

        string media = Media.MediaOf(asset);
        if (media == "video")
        {
            return References.TryGetValue((asset, "$.fallback"), out Definition? fallback) ? fallback : null;
        }

        return media is "image" or "sheet" ? asset : null;
    }

    /// <summary>Compiled reusable 2D tileset definitions.</summary>
    public Dictionary<Definition, Campaigns.TilesetDefinition> Tilesets { get; } = [];

    /// <summary>Compiled multi-layer auto-tiled tilemaps for areas that declare <c>tilemap</c>.</summary>
    public Dictionary<Definition, Campaigns.ResolvedTilemap> AreaTilemaps { get; } = [];

    /// <summary>Per-area overhead roof footprints (<c>area.roofs[]</c>) for both tilemap and terrain/place_mesh areas.</summary>
    public Dictionary<Definition, IReadOnlyList<Campaigns.RoofFootprint>> AreaRoofs { get; } = [];

    /// <summary>Compiled multi-layer auto-tiled tilemaps for combat encounters that declare <c>tilemap</c>.</summary>
    public Dictionary<Definition, Campaigns.ResolvedTilemap> EncounterTilemaps { get; } = [];

    /// <summary>Whether any area in this module set declares a <c>continuous</c> 3D spatial block.</summary>
    public bool HasContinuousAreas => OfType(DefinitionTypes.Area).Any(RustyTales.Core.Domains.ContinuousAreaConfig.IsContinuous);

    /// <summary>The set's advancement definition, if it has one; without one each class has its own experience.</summary>
    public Definition? Advancement { get; internal set; }

    /// <summary>The ruleset's shop resale policy, when it declares one.</summary>
    public Definition? Economy { get; internal set; }

    /// <summary>The ruleset's calendar definition (time scale, day/month/year cycle, daylight window, starting date), when declared.</summary>
    public Definition? Calendar { get; internal set; }

    /// <summary>
    /// Optional positive base-unit exchange rates from <c>economy.exchange</c>,
    /// keyed by local currency ID. Empty when currencies do not convert.
    /// </summary>
    public IReadOnlyDictionary<string, decimal> CurrencyExchange { get; internal set; } = new Dictionary<string, decimal>(StringComparer.Ordinal);

    /// <summary>The set's equipment slots in declaration order; none means characters equip a plain list.</summary>
    public List<Definition> Slots { get; } = [];

    /// <summary>The selected advancement procedure, or experience when the legacy field is used.</summary>
    public string AdvancementKind => Advancement?.Json.TryGetProperty("kind", out System.Text.Json.JsonElement kind) == true
        ? kind.GetString()!
        : "experience";

    /// <summary>Whether experience is divided between a character's classes, each advancing on its own table.</summary>
    public bool ExperienceSplit => AdvancementKind == "experience" && Advancement?.Json.TryGetProperty("experience", out System.Text.Json.JsonElement experience) == true && experience.GetString() == "split";

    /// <summary>Whether experience is counted by character level, with each level taken in a chosen class.</summary>
    public bool ExperienceByCharacter => AdvancementKind == "experience" && Advancement?.Json.TryGetProperty("experience", out System.Text.Json.JsonElement experience) == true && experience.GetString() == "character";

    /// <summary>The track characters' class level gains build, if the set has one.</summary>
    public Definition? LevelTrack => Tracks.Values.FirstOrDefault(track =>
        track.Json.TryGetProperty("from_levels", out System.Text.Json.JsonElement fromLevels) && fromLevels.GetBoolean());

    /// <summary>The track a read names: <c>hit_points</c> (current) or <c>max_hit_points</c> (maximum).</summary>
    public bool TryTrack(string name, out Definition? track, out bool maximum)
    {
        maximum = false;
        if (Tracks.TryGetValue(name, out track))
        {
            return true;
        }

        maximum = name.StartsWith("max_", StringComparison.Ordinal);
        return maximum && Tracks.TryGetValue(name[4..], out track);
    }

    /// <summary>What <c>check.&lt;name&gt;</c> reads while a check resolves.</summary>
    public static IReadOnlyList<string> CheckFields { get; } = ["roll", "total", "target", "margin"];

    internal Dictionary<(string Type, string Module, string Id), Definition> ByKey { get; } = [];

    /// <summary>For each module, the modules its definitions may refer to: itself and its requires.</summary>
    internal Dictionary<string, HashSet<string>> VisibleModules { get; } = [];

    internal Dictionary<(Definition Definition, string Path), CompiledExpression> Expressions { get; } = [];

    internal Dictionary<(Definition Definition, string Path), Definition> References { get; } = [];

    internal Dictionary<(Definition Definition, string Path), Definition> ValueReferences { get; } = [];

    private readonly Dictionary<(string Tag, string RawJson), Definition> _inlineDefinitions = [];

    /// <summary>
    /// Validates and compiles a synthetic inline <c>operations</c> or <c>event</c> definition
    /// constructed by a bounded script (<c>op({ op: "apply", ... })</c> / <c>op({ op: "event", ... })</c>),
    /// caching by raw JSON so repeated invocations reuse the same compiled definition with zero leak.
    /// </summary>
    internal Definition CompileInlineDefinition(string tag, string wrappedJson, out string? error)
    {
        (string, string) cacheKey = (tag, wrappedJson);
        if (_inlineDefinitions.TryGetValue(cacheKey, out Definition? cached))
        {
            error = null;
            return cached;
        }

        using JsonDocument doc = JsonDocument.Parse(wrappedJson);
        JsonElement root = doc.RootElement.Clone();
        List<ModuleDiagnostic> diagnostics = [];
        Definition? definition = DefinitionReader.Read(root, "__inline", "<script>", diagnostics, Domains);
        if (definition is null || diagnostics.Count > 0)
        {
            error = diagnostics.Count > 0
                ? string.Join("; ", diagnostics.Select(d => $"{d.JsonPath}: {d.Message}"))
                : $"Invalid inline {tag} payload.";
            return null!;
        }

        if (ValidateInlinePictureRules(definition) is string pictureError)
        {
            error = pictureError;
            return null!;
        }

        Dictionary<(Definition, string), Definition> resolvedRefs = [];
        Dictionary<(Definition, string), Definition> resolvedValueRefs = [];
        foreach (ReferenceSite site in definition.References)
        {
            if (site.Kind is not ReferenceKind refKind)
            {
                continue;
            }

            DefinitionType? refType = DefinitionReader.FindType(refKind.DefinitionType, Domains);
            if (refType is null)
            {
                error = $"{site.JsonPath}: unknown definition type '{refKind.DefinitionType}'.";
                return null!;
            }

            string? findProblem;
            Definition? target = refKind.IsSound ? FindSound(site.Text, null, out findProblem) : Find(refType, site.Text, out findProblem);
            if (target is null)
            {
                error = $"{site.JsonPath}: {findProblem ?? $"'{site.Text}' is not a loaded {refKind.DefinitionType}."}";
                return null!;
            }

            resolvedRefs[(definition, site.JsonPath)] = target;
            if (!site.IsMapKey)
            {
                resolvedValueRefs[(definition, site.JsonPath)] = target;
            }
        }

        Dictionary<(Definition, string), CompiledExpression> compiledExprs = [];
        foreach (ExpressionSite site in definition.Expressions)
        {
            CompiledExpression? compiled = CompileInlineExpression(site.Text, site.Kind.Roots, site.Kind.Expected, out string? exprErr);
            if (compiled is null)
            {
                error = $"{site.JsonPath}: {exprErr}";
                return null!;
            }

            compiledExprs[(definition, site.JsonPath)] = compiled;
        }

        foreach (KeyValuePair<(Definition, string), Definition> pair in resolvedRefs)
        {
            References[pair.Key] = pair.Value;
        }

        foreach (KeyValuePair<(Definition, string), Definition> pair in resolvedValueRefs)
        {
            ValueReferences[pair.Key] = pair.Value;
        }

        foreach (KeyValuePair<(Definition, string), CompiledExpression> pair in compiledExprs)
        {
            Expressions[pair.Key] = pair.Value;
        }

        _inlineDefinitions[cacheKey] = definition;
        error = null;
        return definition;
    }

    private static string? ValidateInlinePictureRules(Definition definition)
    {
        if (definition.Type == DefinitionTypes.Event
            && definition.Json.TryGetProperty("kind", out JsonElement kindEl)
            && string.Equals(kindEl.GetString(), "picture", StringComparison.Ordinal))
        {
            bool hasPicture = definition.Json.TryGetProperty("picture", out _);
            bool clear = definition.Json.TryGetProperty("clear", out JsonElement clearEl) && clearEl.ValueKind == JsonValueKind.True;
            if (!hasPicture && !clear)
            {
                return "$: A picture event needs either \"picture\" (asset ID) or \"clear\": true.";
            }

            if (hasPicture && clear)
            {
                return "$.clear: A picture event cannot specify both \"picture\" and \"clear\": true.";
            }
        }

        return ValidateInlineSetPictureOps(definition.Json, "$");
    }

    private static string? ValidateInlineSetPictureOps(JsonElement node, string path)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("op", out JsonElement opEl)
                && opEl.ValueKind == JsonValueKind.String
                && string.Equals(opEl.GetString(), "set_picture", StringComparison.Ordinal))
            {
                bool hasPicture = node.TryGetProperty("picture", out _);
                bool clear = node.TryGetProperty("clear", out JsonElement clearEl) && clearEl.ValueKind == JsonValueKind.True;
                if (!hasPicture && !clear)
                {
                    return $"{path}: set_picture needs either \"picture\" (asset ID) or \"clear\": true.";
                }

                if (hasPicture && clear)
                {
                    return $"{path}.clear: set_picture cannot specify both \"picture\" and \"clear\": true.";
                }
            }

            foreach (JsonProperty prop in node.EnumerateObject())
            {
                if (ValidateInlineSetPictureOps(prop.Value, $"{path}.{prop.Name}") is string nestedError)
                {
                    return nestedError;
                }
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in node.EnumerateArray())
            {
                if (ValidateInlineSetPictureOps(item, $"{path}[{index}]") is string nestedError)
                {
                    return nestedError;
                }

                index++;
            }
        }

        return null;
    }

    /// <summary>Parses and type-checks a standalone expression against this loaded ruleset (for <c>expr(...)</c> and inline script ops/events).</summary>
    internal CompiledExpression? CompileInlineExpression(string text, Roots roots, ExprType? expected, out string? error)
    {
        Expr root;
        try
        {
            root = Parser.Parse(text);
        }
        catch (ExpressionException ex)
        {
            error = $"invalid expression '{text}': {ex.Message}";
            return null;
        }

        string defaultModule = Definitions.LastOrDefault()?.Module ?? "";
        ExpressionChecker checker = new(
            this,
            defaultModule,
            roots,
            [],
            [],
            def => TryExpression(def, "$.formula", out CompiledExpression? expr) ? expr!.Type : ExprType.Number,
            _ => false);
        ExprType type;
        try
        {
            type = checker.Check(root);
        }
        catch (ExpressionException ex)
        {
            error = $"in '{text}': {ex.Message}";
            return null;
        }

        if (expected is ExprType exp && type != exp)
        {
            error = $"in '{text}': expected {ExprTypes.Name(exp)}, got {ExprTypes.Name(type)}.";
            return null;
        }

        error = null;
        return new CompiledExpression(text, root, type, checker.Tables);
    }

    internal Dictionary<Definition, CompiledTable> Tables { get; } = [];

    internal Dictionary<Definition, List<Modifier>> Modifiers { get; } = [];

    internal Dictionary<Definition, HashSet<string>> Tags { get; } = [];

    public CompiledExpression Expression(Definition definition, string path) => Expressions[(definition, path)];

    public bool TryExpression(Definition definition, string path, out CompiledExpression? expression)
    {
        return Expressions.TryGetValue((definition, path), out expression);
    }

    public Definition Reference(Definition definition, string path) => References[(definition, path)];

    public Definition? TryReference(Definition definition, string path) =>
        References.TryGetValue((definition, path), out Definition? target) ? target : null;

    public IReadOnlyList<Modifier> ModifiersOf(Definition definition)
    {
        return Modifiers.TryGetValue(definition, out List<Modifier>? modifiers) ? modifiers : [];
    }

    public bool HasTag(Definition definition, string tag)
    {
        return Tags.TryGetValue(definition, out HashSet<string>? tags) && tags.Contains(tag);
    }

    public IReadOnlyCollection<string> TagsOf(Definition definition)
    {
        return Tags.TryGetValue(definition, out HashSet<string>? tags) ? tags : [];
    }

    /// <summary>Gets a checked authored combat policy when one was declared.</summary>
    public CombatBehaviorProfile? CombatBehaviorOf(Definition definition)
    {
        return CombatBehaviors.TryGetValue(definition, out CombatBehaviorProfile? behavior) ? behavior : null;
    }

    public IEnumerable<Definition> OfType(DefinitionType type) => OfTypeNamed(type.Name);

    /// <summary>The definitions of one type, in <see cref="Definitions"/> order. The list only grows, while the rules are being built.</summary>
    private Definition[] OfTypeNamed(string type)
    {
        TypeIndex? sorted = _byType;
        if (sorted?.Count != Definitions.Count)
        {
            sorted = new TypeIndex(Definitions.Count, Definitions.GroupBy(definition => definition.Type.Name, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal));
            _byType = sorted;
        }

        return sorted.Types.TryGetValue(type, out Definition[]? found) ? found : [];
    }

    /// <summary>The first combat definition, or null. Whether someone is down is read from it, many times a step on a crowded map.</summary>
    public Definition? FirstCombat
    {
        get
        {
            // A ruleset with no combat is asked just as often.
            if (!_soughtCombat)
            {
                _firstCombat = OfType(DefinitionTypes.Combat).FirstOrDefault();
                _soughtCombat = true;
            }

            return _firstCombat;
        }
    }

    /// <summary>
    /// Finds a definition by "module:id", or by bare ID when exactly one
    /// module defines it. Returns null with a reason otherwise.
    /// </summary>
    public Definition? Find(DefinitionType type, string reference, out string? problem, string? defaultModule = null)
    {
        problem = null;
        int colon = reference.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0)
        {
            string module = reference[..colon];
            string id = reference[(colon + 1)..];
            if (ByKey.TryGetValue((type.Name, module, id), out Definition? found))
            {
                return found;
            }

            problem = $"There is no {type.Name} '{reference}'. {Known(type)}";
            return null;
        }

        if (defaultModule is not null && ByKey.TryGetValue((type.Name, defaultModule, reference), out Definition? local))
        {
            return local;
        }

        List<Definition> matches = OfType(type).Where(definition => definition.Id == reference).ToList();
        if (matches.Count == 1)
        {
            return matches[0];
        }

        problem = matches.Count == 0
            ? $"There is no {type.Name} '{reference}'. {Known(type)}"
            : $"'{reference}' names a {type.Name} in more than one module ({string.Join(", ", matches.Select(match => match.Module))}); write it as module:id.";
        return null;
    }

    /// <summary>
    /// Finds a sound as a definition's reference to one does: an audio asset, or else a sound_bank, of the module that
    /// <paramref name="reference"/> or <paramref name="module"/> names. A bare ID that this module has not is of the only
    /// module that has one so called. Returns null with a reason otherwise.
    /// </summary>
    public Definition? FindSound(string reference, string? module, out string? problem)
    {
        int colon = reference.IndexOf(':', StringComparison.Ordinal);
        string id = reference[(colon + 1)..];
        string? of = colon < 0 ? module : reference[..colon];
        List<Definition> sounds = [.. OfType(DefinitionTypes.Asset).Where(asset => asset.Id == id && Media.MediaOf(asset) == "audio"), .. OfType(DefinitionTypes.SoundBank).Where(bank => bank.Id == id)];
        List<string> modules = [.. sounds.Select(sound => sound.Module).Distinct()];
        problem = null;
        if (sounds.Find(sound => sound.Module == of) is Definition own)
        {
            return own;
        }

        if (colon < 0 && modules.Count == 1)
        {
            return sounds[0];
        }

        problem = colon < 0 && modules.Count > 1
            ? $"'{reference}' names a sound in more than one module ({string.Join(", ", modules)}); write it as module:id."
            : $"There is no audio asset or sound_bank '{reference}'.";
        return null;
    }

    /// <summary>
    /// Checks an expression written against this rule set as if it were in
    /// <paramref name="module"/>, for example one typed into <c>tales eval</c>.
    /// </summary>
    /// <exception cref="ExpressionException">The expression doesn't parse or type-check.</exception>
    public CompiledExpression Compile(string text, string module, Roots roots)
    {
        Expr root = Parser.Parse(text);
        ExpressionChecker checker = new(this, module, roots, [], [], derived => Stats[derived.Id].Type, _ => false);
        ExprType type = checker.Check(root);
        return new CompiledExpression(text, root, type, checker.Tables);
    }

    public string StatList(bool attributesOnly)
    {
        List<string> ids = Stats.Values
            .Where(stat => !attributesOnly || stat.IsAttribute)
            .Select(stat => stat.Id)
            .Concat(attributesOnly ? [] : Tracks.Keys.SelectMany(id => new[] { id, $"max_{id}" }))
            .Order(StringComparer.Ordinal)
            .ToList();
        string what = attributesOnly ? "Attributes" : "Stats";
        return ids.Count == 0 ? $"No {what.ToLowerInvariant()} are defined." : $"{what}: {string.Join(", ", ids)}.";
    }

    public string Known(DefinitionType type)
    {
        List<string> ids = OfType(type).Select(definition => definition.QualifiedId).ToList();
        return ids.Count == 0 ? $"No {type.Name} definitions are loaded." : $"Known: {string.Join(", ", ids)}.";
    }
}

/// <summary>Cube-object figure binding declared on a <c>figure</c> definition with <c>cube_object</c>.</summary>
public sealed record CubeObjectFigureBinding(
    Definition Asset,
    Definition? SurfaceSet,
    IReadOnlyDictionary<string, string>? Materials,
    double Scale);
