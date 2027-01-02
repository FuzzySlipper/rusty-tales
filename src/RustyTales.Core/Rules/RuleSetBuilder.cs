using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Rules;

/// <summary>
/// Builds a <see cref="RuleSet"/> from the definitions of a resolved module
/// set: resolves references, compiles tables and type-checks expressions.
/// </summary>
public sealed partial class RuleSetBuilder
{
    private readonly RuleSet _rules = new();
    private readonly List<ModuleDiagnostic> _diagnostics;
    private bool _readFiles = true;
    private readonly Dictionary<Definition, ExprType?> _derivedTypes = [];
    private readonly HashSet<Definition> _inferring = [];
    private readonly Dictionary<string, ModuleManifest> _manifests = [];

    private RuleSetBuilder(IReadOnlyList<LoadedModule> modules, List<ModuleDiagnostic> diagnostics)
    {
        _diagnostics = diagnostics;
        foreach (LoadedModule module in modules)
        {
            _manifests[module.Manifest.Id] = module.Manifest;
            if (module.Manifest.Source is DirectoryModuleSource)
            {
                _rules.ModuleSources[module.Manifest.Id] = module.Manifest.Source;
            }

            HashSet<string> visible = [module.Manifest.Id];
            visible.UnionWith(module.Requires.Select(requirement => requirement.Id));
            _rules.VisibleModules[module.Manifest.Id] = visible;
        }
    }

    /// <param name="readFiles">
    /// False skips the checks that read a module's files (assets, attachments,
    /// shaders, meshes): for rebuilding rules whose files were checked when the
    /// module set loaded, such as a campaign adding the areas it generated.
    /// </param>
    public static RuleSet Build(
        IReadOnlyList<LoadedModule> modules,
        IReadOnlyList<Definition> definitions,
        List<ModuleDiagnostic> diagnostics,
        DomainRegistry domains,
        bool readFiles = true,
        RuleSet? seedAssetsFrom = null)
    {
        RuleSetBuilder builder = new(modules, diagnostics) { _readFiles = readFiles };
        builder._rules.Domains = domains;
        if (seedAssetsFrom is not null)
        {
            foreach ((Definition asset, (int Width, int Height) size) in seedAssetsFrom.ImageSizes)
            {
                builder._rules.ImageSizes[asset] = size;
            }

            foreach ((Definition asset, Kernel.Modules.PngRgba map) in seedAssetsFrom.MapImages)
            {
                builder._rules.MapImages[asset] = map;
            }

            foreach ((Definition asset, Campaigns.CubeObjectData model) in seedAssetsFrom.CubeObjects)
            {
                builder._rules.CubeObjects[asset] = model;
            }

            foreach (((Definition Area, string Path) key, Domains.PlaceMeshBinary bin) in seedAssetsFrom.PlaceMeshes)
            {
                builder._rules.PlaceMeshes[key] = bin;
            }

            foreach ((Definition areaKey, Domains.SectorManifest manifest) in seedAssetsFrom.SectorManifests)
            {
                builder._rules.SectorManifests[areaKey] = manifest;
            }

            foreach ((string modId, ModuleSource modSource) in seedAssetsFrom.ModuleSources)
            {
                builder._rules.ModuleSources[modId] = modSource;
            }

            foreach (((Definition Owner, string Path) key, List<IReadOnlyList<string>> layers) in seedAssetsFrom.TilemapLayerFiles)
            {
                builder._rules.TilemapLayerFiles[key] = layers;
            }
        }

        builder.Index(definitions);
        builder.ResolveReferences();
        bool referencesClean = diagnostics.Count == 0;
        builder.CompileTables();
        builder.CheckExpressions();
        builder.CompileModifiers();
        builder.CheckCharacters();
        builder.CheckAdvancement();
        builder.CheckCurrencies();
        builder.CheckEconomy();
        builder.CheckGrants();
        builder.CheckActions();
        builder.CheckCombatBehaviors();
        builder.CheckCampaigns();
        builder.CheckChoices();
        builder.CheckInteraction();
        builder.CheckVariables();
        builder.CheckRenderers();
        builder.CheckGenerators();
        builder._rules.Modules = modules;
        builder.RunDomainChecks(referencesClean && builder._rules.OfType(DefinitionTypes.Area).All(builder.HasMap));
        return builder._rules;
    }

    /// <summary>Whether an area's cells are known; the errors in its tilemap have been reported when they aren't.</summary>
    private bool HasMap(Definition area) =>
        area.Json.TryGetProperty("map", out _) || area.Json.TryGetProperty("continuous", out _) || _rules.AreaTilemaps.ContainsKey(area);

    /// <summary>Registered domains' checks across the whole set, which read any reference and any area's map.</summary>
    private void RunDomainChecks(bool indexed)
    {
        if (!indexed)
        {
            return;
        }

        foreach ((string _, DefinitionSetCheck check) in _rules.Domains.SetChecks)
        {
            check(_rules, _diagnostics.Add);
        }
    }

    private void Index(IReadOnlyList<Definition> definitions)
    {
        foreach (Definition definition in definitions)
        {
            (string, string, string) key = (definition.Type.Name, definition.Module, definition.Id);
            if (_rules.ByKey.TryGetValue(key, out Definition? existing))
            {
                Error(definition, "definition.duplicate", "$.id",
                    $"{definition.Module} already has a {definition.Type.Name} '{definition.Id}' in {existing.File}. Give one of them another ID.");
                continue;
            }

            _rules.ByKey[key] = definition;
            _rules.Definitions.Add(definition);
            if (definition.Json.TryGetProperty("tags", out JsonElement tags) && tags.ValueKind == JsonValueKind.Array)
            {
                HashSet<string> set = new(StringComparer.Ordinal);
                foreach (JsonElement tag in tags.EnumerateArray())
                {
                    if (tag.ValueKind == JsonValueKind.String)
                    {
                        set.Add(tag.GetString()!);
                    }
                }

                if (set.Count > 0)
                {
                    _rules.Tags[definition] = set;
                }
            }
        }

        foreach (Definition variable in _rules.OfType(DefinitionTypes.Variable))
        {
            bool area = variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area";
            Dictionary<string, Definition> variables = area ? _rules.AreaVariables : _rules.Variables;
            if (!variables.TryAdd(variable.Id, variable))
            {
                Error(variable, "variable.duplicate", "$.id", $"{(area ? "Area" : "Campaign")} variable '{variable.Id}' is already declared in {variables[variable.Id].QualifiedId}. Variable names are shared by the module set within each scope.");
            }
        }

        foreach (Definition state in _rules.OfType(DefinitionTypes.ItemState))
        {
            if (Characters.ItemStates.BuiltIn.ContainsKey(state.Id))
            {
                Error(state, "item-state.reserved", "$.id", $"'{state.Id}' is a built-in item state ({string.Join(", ", Characters.ItemStates.BuiltIn.Keys)}): items carry it from unknown_name, cursed and charges. Use another ID.");
            }
            else if (!_rules.ItemStates.TryAdd(state.Id, state))
            {
                Error(state, "item-state.duplicate", "$.id", $"Item state '{state.Id}' is already declared in {_rules.ItemStates[state.Id].QualifiedId}. Item state names are shared by the module set, as item.state.<id> reads them.");
            }
        }

        foreach (Definition currency in _rules.OfType(DefinitionTypes.Currency))
        {
            if (!_rules.Currencies.TryAdd(currency.Id, currency))
            {
                Error(currency, "currency.duplicate", "$.id", $"Currency '{currency.Id}' is already defined in {_rules.Currencies[currency.Id].QualifiedId}. Currency IDs are shared by the whole module set; use another ID.");
            }
        }

        HashSet<string> trackNames = [];
        foreach (Definition track in _rules.OfType(DefinitionTypes.Track))
        {
            if (RuleSet.BuiltInStats.ContainsKey(track.Id) || trackNames.Contains(track.Id) || RuleSet.BuiltInStats.ContainsKey($"max_{track.Id}"))
            {
                Error(track, "track.duplicate", "$.id", $"'{track.Id}' would hide a built-in or another track's max_ name. Use another ID.");
                continue;
            }

            if (!_rules.Tracks.TryAdd(track.Id, track))
            {
                Error(track, "track.duplicate", "$.id", $"Track '{track.Id}' is already defined in {_rules.Tracks[track.Id].QualifiedId}. Track IDs are shared by the whole module set.");
                continue;
            }

            trackNames.Add(track.Id);
            trackNames.Add($"max_{track.Id}");
        }

        List<Definition> levelTracks = _rules.Tracks.Values
            .Where(track => track.Json.TryGetProperty("from_levels", out JsonElement fromLevels) && fromLevels.GetBoolean())
            .ToList();
        foreach (Definition extra in levelTracks.Skip(1))
        {
            Error(extra, "track.from-levels", "$.from_levels", $"Only one track can have from_levels; {levelTracks[0].QualifiedId} already does.");
        }

        foreach (Definition track in _rules.Tracks.Values.Where(track => !track.Json.TryGetProperty("max", out _) && !levelTracks.Contains(track)))
        {
            Error(track, "track.max", "$", $"Track '{track.Id}' needs a \"max\" expression (or \"from_levels\": true): characters have nothing else to take its maximum from.");
        }

        foreach (Definition character in _rules.OfType(DefinitionTypes.Character).Where(character => character.TryGet("vitals", out _)))
        {
            List<string> given = character.TryGet("vitals.tracks", out JsonElement tracks)
                ? tracks.EnumerateObject().Select(entry => entry.Name).ToList()
                : [];
            foreach (Definition track in _rules.Tracks.Values.Where(track => !track.Json.TryGetProperty("max", out _) && !given.Contains(track.Id)))
            {
                Error(character, "track.max", "$.vitals",
                    $"Track '{track.Id}' doesn't compute a maximum, so the character must give one: \"vitals\": {{ \"tracks\": {{ \"{track.Id}\": \"2d8\" }} }}.");
            }
        }

        // Class levels give hp exactly when a track is built from level gains.
        foreach (Definition characterClass in _rules.OfType(DefinitionTypes.Class))
        {
            int index = 0;
            foreach (JsonElement level in characterClass.Json.GetProperty("levels").EnumerateArray())
            {
                bool gains = level.TryGetProperty("hp", out _) || level.TryGetProperty("hp_bonus", out _);
                if (gains && levelTracks.Count == 0)
                {
                    Error(characterClass, "track.from-levels", $"$.levels[{index}]",
                        "Class levels gain \"hp\", but no track has \"from_levels\": true to receive it. Add one, for example { \"type\": \"track\", \"id\": \"hit_points\", \"name\": \"Hit points\", \"from_levels\": true }, or leave hp out.");
                    break;
                }

                if (!level.TryGetProperty("hp", out _) && levelTracks.Count > 0)
                {
                    Error(characterClass, "track.from-levels", $"$.levels[{index}]",
                        $"{levelTracks[0].QualifiedId} is built from class levels, so each level needs \"hp\": what it gains.");
                }

                index++;
            }
        }

        foreach (Definition definition in _rules.Definitions)
        {
            if (definition.Type != DefinitionTypes.Attribute && definition.Type != DefinitionTypes.Derived)
            {
                continue;
            }

            if (trackNames.Contains(definition.Id))
            {
                Error(definition, "stat.duplicate", "$.id", $"'{definition.Id}' is a track's name (tracks are read as <id> and max_<id>). Use another ID.");
                continue;
            }

            if (RuleSet.BuiltInStats.ContainsKey(definition.Id))
            {
                Error(definition, "stat.reserved", "$.id", $"'{definition.Id}' is a built-in stat every creature has. Use another ID.");
            }
            else if (_rules.Stats.TryGetValue(definition.Id, out Stat? existing))
            {
                Error(definition, "stat.duplicate", "$.id",
                    $"Stat '{definition.Id}' is already defined as a {existing.Definition.Type.Name} in {existing.Definition.QualifiedId} ({existing.Definition.File}). Stat IDs are shared by the whole module set; use another ID.");
            }
            else
            {
                // Attributes are numbers; a derived value's type is filled in when it is inferred.
                _rules.Stats[definition.Id] = new Stat(definition.Id, definition, ExprType.Number);
            }
        }
    }

    private void ResolveReferences()
    {
        foreach (Definition definition in _rules.Definitions)
        {
            foreach (ReferenceSite site in definition.References)
            {
                switch (site.Kind)
                {
                    case ReferenceKind reference:
                        Definition? target = ResolveReference(definition, site.SourceModule ?? definition.Module, reference, site.Text, site.JsonPath);
                        if (target is not null)
                        {
                            _rules.References[(definition, site.JsonPath)] = target;
                            if (!site.IsMapKey)
                            {
                                _rules.ValueReferences[(definition, site.JsonPath)] = target;
                            }
                            if (reference.Slot is string slot && target.Type == DefinitionTypes.Asset && Media.Problem(slot, target) is string unfit)
                            {
                                Error(definition, "reference.media", site.JsonPath, unfit);
                            }
                            else if (target.Type == DefinitionTypes.Asset && Media.IsSvg(target) && definition.Type != DefinitionTypes.Skin)
                            {
                                Error(definition, "reference.media", site.JsonPath,
                                    $"{target.QualifiedId} is an SVG image, which is only supported on DOM-rendered skin UI slots (not {definition.Type.Name} '{definition.QualifiedId}'). Use an 8-bit RGBA PNG for world, sprite, and non-skin picture assets.");
                            }
                        }

                        break;
                    case StatKind stat:
                        CheckStat(definition, site, stat);
                        break;
                    case SharedIdKind shared:
                        if (Shared(shared.DefinitionType).TryGetValue(site.Text, out Definition? named))
                        {
                            _rules.References[(definition, site.JsonPath)] = named;
                        }
                        else
                        {
                            string known = string.Join(", ", Shared(shared.DefinitionType).Keys);
                            Error(definition, "reference.not-found", site.JsonPath,
                                $"'{site.Text}' is not a {shared.DefinitionType}. {(known.Length == 0 ? $"This module set has no {shared.DefinitionType} definitions." : $"IDs, written without a module: {known}.")}");
                        }

                        break;
                }
            }
        }
    }

    private Dictionary<string, Definition> Shared(string type) => type == DefinitionTypes.Track.Name ? _rules.Tracks : _rules.Currencies;

    private void CheckStat(Definition definition, ReferenceSite site, StatKind kind)
    {
        if (!_rules.Stats.TryGetValue(site.Text, out Stat? stat))
        {
            Error(definition, "reference.stat", site.JsonPath, $"'{site.Text}' is not a stat. {StatList(kind.AttributesOnly)}");
        }
        else if (kind.AttributesOnly && !stat.IsAttribute)
        {
            Error(definition, "reference.stat", site.JsonPath, $"'{site.Text}' is a derived value, but an attribute is needed here. {StatList(true)}");
        }
    }

    private Definition? ResolveReference(Definition from, string sourceModule, ReferenceKind reference, string text, string path)
    {
        if (reference.IsSound)
        {
            int colon = text.IndexOf(':', StringComparison.Ordinal);
            string module = colon < 0 ? sourceModule : text[..colon];
            string id = colon < 0 ? text : text[(colon + 1)..];
            if (!_rules.VisibleModules[sourceModule].Contains(module))
            {
                Error(from, "reference.module", path,
                    $"'{text}' refers to module '{module}', which '{sourceModule}' does not require. A module can refer only to itself and the modules in its own requires; add {{ \"id\": \"{module}\", \"version\": \"...\" }} to requires.");
                return null;
            }

            if (_rules.ByKey.TryGetValue(("asset", module, id), out Definition? assetFound))
            {
                return assetFound;
            }

            if (_rules.ByKey.TryGetValue(("sound_bank", module, id), out Definition? bankFound))
            {
                return bankFound;
            }

            List<string> known = _rules.OfType(DefinitionTypes.Asset).Where(d => d.Module == module && Media.MediaOf(d) == "audio").Select(d => d.Id)
                .Concat(_rules.OfType(DefinitionTypes.SoundBank).Where(d => d.Module == module).Select(d => d.Id))
                .ToList();
            string list = known.Count == 0 ? $"'{module}' has no audio asset or sound_bank definitions." : $"audio asset / sound_bank IDs in '{module}': {string.Join(", ", known)}.";
            string hint = colon < 0 ? " To refer to another module's definition, write module:id." : "";
            Error(from, "reference.not-found", path, $"There is no audio asset or sound_bank '{id}' in module '{module}'. {list}{hint}");
            return null;
        }

        if (reference.DefinitionType == "asset" && reference.Slot == "picture")
        {
            int colon = text.IndexOf(':', StringComparison.Ordinal);
            string module = colon < 0 ? sourceModule : text[..colon];
            string id = colon < 0 ? text : text[(colon + 1)..];
            if (!_rules.VisibleModules[sourceModule].Contains(module))
            {
                Error(from, "reference.module", path,
                    $"'{text}' refers to module '{module}', which '{sourceModule}' does not require. A module can refer only to itself and the modules in its own requires; add {{ \"id\": \"{module}\", \"version\": \"...\" }} to requires.");
                return null;
            }

            if (_rules.ByKey.TryGetValue(("asset", module, id), out Definition? assetFound))
            {
                return assetFound;
            }

            if (_rules.ByKey.TryGetValue(("vignette", module, id), out Definition? vignetteFound))
            {
                return vignetteFound;
            }

            List<string> known = _rules.OfType(DefinitionTypes.Asset).Where(d => d.Module == module && Media.MediaOf(d) != "audio").Select(d => d.Id)
                .Concat(_rules.OfType(DefinitionTypes.Vignette).Where(d => d.Module == module).Select(d => d.Id))
                .ToList();
            string list = known.Count == 0 ? $"'{module}' has no visual asset or vignette definitions." : $"visual asset / vignette IDs in '{module}': {string.Join(", ", known)}.";
            string hint = colon < 0 ? " To refer to another module's definition, write module:id." : "";
            Error(from, "reference.not-found", path, $"There is no visual asset or vignette '{id}' in module '{module}'. {list}{hint}");
            return null;
        }

        return Resolve(from, sourceModule, DefinitionReader.FindType(reference.DefinitionType, _rules.Domains)!, text, path);
    }

    private Definition? Resolve(Definition from, string sourceModule, DefinitionType type, string text, string path)
    {
        int colon = text.IndexOf(':', StringComparison.Ordinal);
        string module = colon < 0 ? sourceModule : text[..colon];
        string id = colon < 0 ? text : text[(colon + 1)..];
        if (!_rules.VisibleModules[sourceModule].Contains(module))
        {
            Error(from, "reference.module", path,
                $"'{text}' refers to module '{module}', which '{sourceModule}' does not require. A module can refer only to itself and the modules in its own requires; add {{ \"id\": \"{module}\", \"version\": \"...\" }} to requires.");
            return null;
        }

        if (_rules.ByKey.TryGetValue((type.Name, module, id), out Definition? found))
        {
            return found;
        }

        List<string> known = _rules.OfType(type).Where(definition => definition.Module == module).Select(definition => definition.Id).ToList();
        string list = known.Count == 0 ? $"'{module}' has no {type.Name} definitions." : $"{type.Name} IDs in '{module}': {string.Join(", ", known)}.";
        string hint = colon < 0 ? " To refer to another module's definition, write module:id." : "";
        Error(from, "reference.not-found", path, $"There is no {type.Name} '{id}' in module '{module}'. {list}{hint}");
        return null;
    }

    private void CompileTables()
    {
        foreach (Definition definition in _rules.OfType(DefinitionTypes.Table))
        {
            CompiledTable table = new(definition);
            _rules.Tables[definition] = table;
            foreach ((int first, int second) in table.Overlaps())
            {
                Error(definition, "table.overlap", $"$.rows[{second}]",
                    $"Rows {first} and {second} match the same keys, so a lookup could find either. Make their keys or ranges distinct.");
            }
        }
    }

    private void CheckExpressions()
    {
        foreach (Definition derived in _rules.OfType(DefinitionTypes.Derived))
        {
            InferDerived(derived);
        }

        foreach (Definition definition in _rules.Definitions)
        {
            foreach (ExpressionSite site in definition.Expressions)
            {
                if (definition.Type == DefinitionTypes.Derived)
                {
                    continue;
                }

                Compile(definition, site);
            }
        }
    }

    private ExprType? InferDerived(Definition derived)
    {
        if (_derivedTypes.TryGetValue(derived, out ExprType? known))
        {
            return known;
        }

        ExpressionSite site = derived.Expressions.Single();
        if (!_inferring.Add(derived))
        {
            return null;
        }

        CompiledExpression? compiled = Compile(derived, site);
        _inferring.Remove(derived);
        _derivedTypes[derived] = compiled?.Type;
        if (compiled is not null && _rules.Stats.TryGetValue(derived.Id, out Stat? stat) && stat.Definition == derived)
        {
            _rules.Stats[derived.Id] = stat with { Type = compiled.Type };
        }

        return compiled?.Type;
    }

    private CompiledExpression? Compile(Definition definition, ExpressionSite site)
    {
        Expr root;
        try
        {
            root = Parser.Parse(site.Text);
        }
        catch (ExpressionException exception)
        {
            ExpressionError(definition, site, "expression.syntax", exception);
            return null;
        }

        ExpressionChecker checker = new(_rules, site.SourceModule ?? definition.Module, RootsAt(definition, site), UseParametersAt(definition, site), ConditionValues(definition), InferDerived, IsInferring, BehaviorParameters(definition), definition.Type == DefinitionTypes.Generator ? Generation.GenNames.Of(definition, _rules) : null);
        ExprType type;
        try
        {
            type = checker.Check(root);
        }
        catch (ExpressionException exception)
        {
            ExpressionError(definition, site, "expression.type", exception);
            return null;
        }

        if (site.Kind.Expected is ExprType expected && type != expected)
        {
            Error(definition, "expression.type", site.JsonPath,
                $"In '{site.Text}': this field needs a {ExprTypes.Name(expected)}, but the expression gives a {ExprTypes.Name(type)}.");
            return null;
        }

        CompiledExpression compiled = new(site.Text, root, type, checker.Tables);
        _rules.Expressions[(definition, site.JsonPath)] = compiled;
        return compiled;
    }

    /// <summary>What an expression may read. The turn effects of a condition that continues outside fights have no fight to read there.</summary>
    private static Roots RootsAt(Definition definition, ExpressionSite site) =>
        definition.Type == DefinitionTypes.Condition
        && Conditions.ActiveCondition.ContinuesOutsideFights(definition)
        && (site.JsonPath.StartsWith("$.each_turn", StringComparison.Ordinal) || site.JsonPath.StartsWith("$.end_of_turn", StringComparison.Ordinal))
            ? site.Kind.Roots & ~Roots.Combat
            : site.Kind.Roots;

    private void CompileModifiers()
    {
        foreach (Definition definition in _rules.Definitions)
        {
            if (!definition.Json.TryGetProperty("modifiers", out JsonElement modifiers))
            {
                continue;
            }

            List<Modifier> list = [];
            int index = 0;
            foreach (JsonElement modifier in modifiers.EnumerateArray())
            {
                string path = $"$.modifiers[{index}]";
                index++;
                bool hasValue = _rules.TryExpression(definition, $"{path}.value", out CompiledExpression? value);
                bool hasMultiplier = _rules.TryExpression(definition, $"{path}.multiplier", out CompiledExpression? multiplier);
                if (modifier.TryGetProperty("damage_type", out JsonElement damageType))
                {
                    if (!hasValue && !hasMultiplier)
                    {
                        continue;
                    }

                    _rules.TryExpression(definition, $"{path}.against", out CompiledExpression? against);
                    list.Add(new Modifier(null, null, value, path, against, DamageType: damageType.GetString()!, Multiplier: multiplier));
                    continue;
                }

                if (modifier.TryGetProperty("outgoing_damage", out JsonElement outgoingDamage))
                {
                    if (!hasValue && !hasMultiplier)
                    {
                        continue;
                    }

                    _rules.TryExpression(definition, $"{path}.against", out CompiledExpression? against);
                    bool whenUsed = modifier.TryGetProperty("when_used", out JsonElement wuEl) && wuEl.ValueKind == JsonValueKind.True;
                    list.Add(new Modifier(
                        null,
                        null,
                        value,
                        path,
                        against,
                        Multiplier: multiplier,
                        OutgoingDamageType: outgoingDamage.GetString()!,
                        WhenUsed: whenUsed));
                    continue;
                }

                if (!hasValue)
                {
                    continue;
                }

                if (modifier.TryGetProperty("stat", out JsonElement stat))
                {
                    string id = stat.GetString()!;
                    if (_rules.Stats.TryGetValue(id, out Stat? target) && target.Type != ExprType.Number)
                    {
                        Error(definition, "expression.type", $"{path}.stat", $"Modifiers add numbers, but stat '{id}' is {ExprTypes.Name(target.Type)}.");
                        continue;
                    }

                    if (Reads(value!.Root, id))
                    {
                        Error(definition, "modifier.loop", $"{path}.value",
                            $"This modifier adds to {id} but reads self.{id}, so {id} would depend on itself. Read other stats instead.");
                        continue;
                    }

                    list.Add(new Modifier(id, null, value, path));
                }
                else if (_rules.References.TryGetValue((definition, $"{path}.track"), out Definition? track))
                {
                    list.Add(new Modifier(null, null, value!, path, Track: track));
                }
                else if (modifier.TryGetProperty("location", out JsonElement locEl))
                {
                    list.Add(new Modifier(null, null, value!, path, Location: locEl.GetString()!));
                }
                else if (_rules.References.TryGetValue((definition, $"{path}.check"), out Definition? check))
                {
                    _rules.TryExpression(definition, $"{path}.against", out CompiledExpression? against);
                    list.Add(new Modifier(null, check, value!, path, against));
                }
            }

            _rules.Modifiers[definition] = list;
        }
    }

    private void CheckValueType(Definition owner, string path, Definition variable)
    {
        ExprTypes.TryParse(variable.Json.GetProperty("value_type").GetString()!, out ExprType expected);
        if (_rules.TryExpression(owner, path, out CompiledExpression? value) && value!.Type != expected)
        {
            Error(owner, "expression.type", path, $"In '{value.Text}': {variable.Type.Name} '{variable.Id}' is {ExprTypes.Name(expected)}, but this gives a {ExprTypes.Name(value.Type)}.");
        }
    }

    private void CheckEntry(Definition owner, string areaPath, string entry, string entryPath)
    {
        if (_rules.References.TryGetValue((owner, areaPath), out Definition? area) && !area.Json.GetProperty("entries").TryGetProperty(entry, out _))
        {
            string known = string.Join(", ", area.Json.GetProperty("entries").EnumerateObject().Select(property => property.Name));
            Error(owner, "area.entry", entryPath, $"Area {area.QualifiedId} has no entry '{entry}'. Its entries: {known}.");
        }
    }

    /// <summary>Checks an item_state key and its expression value type (shared by set_item_state, enchant_item, and give_item.state).</summary>
    private void CheckItemStateAssignment(Definition definition, string key, string keyPath, string valuePath, string ruleId)
    {
        ExprType expected;
        if (Characters.ItemStates.BuiltIn.TryGetValue(key, out ExprType builtIn))
        {
            expected = builtIn;
        }
        else if (_rules.ItemStates.TryGetValue(key, out Definition? declared) && _rules.VisibleModules[definition.Module].Contains(declared.Module))
        {
            ExprTypes.TryParse(declared.Json.GetProperty("value_type").GetString()!, out expected);
        }
        else
        {
            List<string> known = [.. Characters.ItemStates.BuiltIn.Keys, .. _rules.ItemStates.Values.Where(state => _rules.VisibleModules[definition.Module].Contains(state.Module)).Select(state => state.Id).Order(StringComparer.Ordinal)];
            Error(definition, ruleId, keyPath, $"'{key}' is not item state this module can see. Item state: {string.Join(", ", known)}. Declare it with an item_state definition (in this module or one it requires).");
            return;
        }

        if (_rules.TryExpression(definition, valuePath, out CompiledExpression? value) && value!.Type != expected)
        {
            Error(definition, "expression.type", valuePath, $"In '{value.Text}': item state '{key}' is {ExprTypes.Name(expected)}, but this gives a {ExprTypes.Name(value.Type)}.");
        }
    }

    /// <summary>Finds check operations under an element and checks their outcome tiers.</summary>
    private void WalkOperations(Definition definition, JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (definition.Type == DefinitionTypes.Action
                && element.TryGetProperty("op", out JsonElement timedOp) && timedOp.ValueKind == JsonValueKind.String && timedOp.GetString() == "apply_condition"
                && element.TryGetProperty("duration_ms", out _))
            {
                Error(definition, "action.duration-ms", $"{path}.duration_ms", "A turn-based action's conditions last a number of rounds, and the game clock doesn't run in a turn-based fight; use rounds. duration_ms is for operations where the clock runs: a timed action's hit, an event, an item or a spell.");
            }

            if (element.TryGetProperty("op", out JsonElement applied) && applied.ValueKind == JsonValueKind.String && applied.GetString() == "apply_condition"
                && element.TryGetProperty("values", out JsonElement given)
                && _rules.References.TryGetValue((definition, $"{path}.condition"), out Definition? condition))
            {
                List<string> declared = ConditionValues(condition);
                foreach (JsonProperty value in given.EnumerateObject().Where(value => !declared.Contains(value.Name)))
                {
                    string known = declared.Count == 0 ? $"{condition.QualifiedId} declares no values." : $"Its values: {string.Join(", ", declared)}.";
                    Error(definition, "condition.value", $"{path}.values.{value.Name}", $"'{value.Name}' is not a value of {condition.QualifiedId}. {known}");
                }
            }

            if (element.TryGetProperty("op", out JsonElement setState) && setState.ValueKind == JsonValueKind.String
                && setState.GetString() is "set_item_state" or "enchant_item"
                && element.TryGetProperty("state", out JsonElement stateKey) && stateKey.ValueKind == JsonValueKind.String)
            {
                CheckItemStateAssignment(definition, stateKey.GetString()!, $"{path}.state", $"{path}.value", "operation.set-item-state");
            }

            if (element.TryGetProperty("op", out JsonElement giveOp) && giveOp.ValueKind == JsonValueKind.String && giveOp.GetString() is "give_item" or "enchant_item")
            {
                string opName = giveOp.GetString()!;
                string opRule = opName == "give_item" ? "operation.give-item" : "operation.enchant-item";
                if (opName == "give_item"
                    && element.TryGetProperty("state", out JsonElement giveState) && giveState.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty prop in giveState.EnumerateObject())
                    {
                        CheckItemStateAssignment(definition, prop.Name, $"{path}.state.{prop.Name}", $"{path}.state.{prop.Name}", opRule);
                    }
                }

                if (element.TryGetProperty("cost", out JsonElement opCost) && opCost.ValueKind == JsonValueKind.Number && opCost.TryGetDecimal(out decimal parsedCost) && parsedCost < 0m)
                {
                    Error(definition, opRule, $"{path}.cost", $"{opName} cost must be nonnegative.");
                }

                if (element.TryGetProperty("weight", out JsonElement opWeight) && opWeight.ValueKind == JsonValueKind.Number && opWeight.TryGetDecimal(out decimal parsedWeight) && parsedWeight < 0m)
                {
                    Error(definition, opRule, $"{path}.weight", $"{opName} weight must be nonnegative.");
                }
            }

            if (element.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "check"
                && element.TryGetProperty("outcomes", out JsonElement outcomes)
                && _rules.References.TryGetValue((definition, $"{path}.check"), out Definition? check))
            {
                CheckOutcomes(definition, check, outcomes, $"{path}.outcomes");
            }

            if (element.TryGetProperty("op", out op) && op.ValueKind == JsonValueKind.String && op.GetString() == "reduce_damage"
                && !element.TryGetProperty("amount", out _) && !element.TryGetProperty("fraction", out _))
            {
                Error(definition, "operation.reduce-damage", path, "reduce_damage needs an \"amount\" or \"fraction\" to change pending damage.");
            }

            if (element.TryGetProperty("op", out op) && op.ValueKind == JsonValueKind.String && op.GetString() == "take_item"
                && !element.TryGetProperty("item", out _) && !element.TryGetProperty("place", out _))
            {
                Error(definition, "operation.take-item", path, "take_item needs either \"place\" (opaque EntityPlace handle) or \"item\" (item definition ID).");
            }

            if (element.TryGetProperty("op", out op) && op.ValueKind == JsonValueKind.String && op.GetString() == "set_picture")
            {
                bool hasPic = element.TryGetProperty("picture", out _);
                bool clearPic = element.TryGetProperty("clear", out JsonElement clearEl) && clearEl.ValueKind == JsonValueKind.True;
                if (!hasPic && !clearPic)
                {
                    Error(definition, "operation.set-picture", path, "set_picture needs either \"picture\" (asset ID) or \"clear\": true.");
                }
                else if (hasPic && clearPic)
                {
                    Error(definition, "operation.set-picture", $"{path}.clear", "set_picture cannot specify both \"picture\" and \"clear\": true.");
                }
            }

            if (element.TryGetProperty("op", out op) && op.ValueKind == JsonValueKind.String && op.GetString() == "strike"
                && Domains.SurfaceSounds.Problem(element) is string strikeProblem)
            {
                Error(definition, "operation.strike", path, strikeProblem);
            }

            if (element.TryGetProperty("op", out op) && op.ValueKind == JsonValueKind.String && op.GetString() == "grant_budget"
                && _rules.References.TryGetValue((definition, $"{path}.track"), out Definition? resource)
                && resource.Type != DefinitionTypes.Track)
            {
                Error(definition, "operation.grant-budget", $"{path}.track", $"'{resource.QualifiedId}' is not a resource track.");
            }

            if (element.TryGetProperty("op", out op) && op.ValueKind == JsonValueKind.String && op.GetString() == "reduce_damage"
                && _rules.References.TryGetValue((definition, $"{path}.shield_track"), out Definition? shield)
                && shield.Type != DefinitionTypes.Track)
            {
                Error(definition, "operation.reduce-damage", $"{path}.shield_track", $"'{shield.QualifiedId}' is not a resource track.");
            }

            if (element.TryGetProperty("op", out op) && op.ValueKind == JsonValueKind.String && op.GetString() is "alter_stat" or "set_stat"
                && element.TryGetProperty("stat", out JsonElement alterStat) && alterStat.ValueKind == JsonValueKind.String)
            {
                string opName = op.GetString()!;
                string statName = alterStat.GetString()!;
                bool validStat = statName == "age"
                    || (_rules.Stats.TryGetValue(statName, out Stat? targetStat) && targetStat.Type == ExprType.Number)
                    || (_rules.TryTrack(statName, out _, out bool maximum) && maximum);
                if (!validStat)
                {
                    Error(definition, "operation.alter-stat", $"{path}.stat",
                        $"'{statName}' cannot be altered by {opName}. Use \"age\", a numeric stat/attribute, or \"max_<track>\". {_rules.StatList(false)}");
                }
            }

            if (element.TryGetProperty("op", out op) && op.ValueKind == JsonValueKind.String && op.GetString() == "set_palette"
                && element.TryGetProperty("palette", out JsonElement painted) && painted.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty zone in painted.EnumerateObject())
                {
                    string color = zone.Value.ValueKind == JsonValueKind.String ? zone.Value.GetString()! : "";
                    if (color.Length > 0 && FigurePalette.Problem(color) is string wrong)
                    {
                        Error(definition, "operation.set-palette", $"{path}.palette.{zone.Name}", $"{wrong} An empty string clears the zone back to the figure's own colour.");
                    }
                }
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                WalkOperations(definition, property.Value, $"{path}.{property.Name}");
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in element.EnumerateArray())
            {
                WalkOperations(definition, item, $"{path}[{index}]");
                index++;
            }
        }
    }

    private void CheckOutcomes(Definition owner, Definition check, JsonElement outcomes, string path)
    {
        List<string> tiers = ["success", "failure"];
        if (check.Json.TryGetProperty("tiers", out JsonElement declared))
        {
            tiers.AddRange(declared.EnumerateArray().Select(tier => tier.GetProperty("name").GetString()!));
        }

        foreach (JsonProperty outcome in outcomes.EnumerateObject())
        {
            if (!tiers.Contains(outcome.Name))
            {
                Error(owner, "action.outcomes", $"{path}.{outcome.Name}",
                    $"'{outcome.Name}' is not an outcome of check {check.QualifiedId}. Its outcomes: {string.Join(", ", tiers)}.");
            }
        }
    }

    private void CheckUse(Definition owner, JsonElement use, string path, Definition action)
    {
        List<string> parameters = UseParameters(action);
        bool fromItem = use.TryGetProperty("from_item", out _);
        foreach (JsonProperty argument in use.EnumerateObject())
        {
            if (argument.Name is "action" or "name" or "from_item")
            {
                continue;
            }

            if (!parameters.Contains(argument.Name))
            {
                string known = parameters.Count == 0 ? $"{action.QualifiedId} has no parameters." : $"Parameters of {action.QualifiedId}: {string.Join(", ", parameters)}.";
                Error(owner, "use.parameter", $"{path}.{argument.Name}", $"'{argument.Name}' is not a parameter of the action. {known}");
            }
        }

        foreach (string parameter in parameters.Where(parameter => !use.TryGetProperty(parameter, out _)))
        {
            if (!fromItem)
            {
                Error(owner, "use.parameter", path,
                    $"This use of {action.QualifiedId} doesn't give its parameter '{parameter}'. Add \"{parameter}\": an expression, or \"from_item\" to take it from an equipped item.");
            }
        }

        HashSet<string> sharedInputNames = new(SharedParameters(action), StringComparer.Ordinal);
        if (action.Json.TryGetProperty("shared", out JsonElement sharedMap) && sharedMap.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in sharedMap.EnumerateObject())
            {
                if (_rules.Expressions.TryGetValue((action, $"$.shared.{prop.Name}"), out CompiledExpression? sharedExpr))
                {
                    CollectUseReads(sharedExpr.Root, sharedInputNames);
                }
            }
        }

        foreach (string sharedName in sharedInputNames)
        {
            if (parameters.Contains(sharedName)
                && use.TryGetProperty(sharedName, out _)
                && _rules.Expressions.TryGetValue((owner, $"{path}.{sharedName}"), out CompiledExpression? paramExpr)
                && FirstTargetDependentRead(paramExpr.Root) is string targetRead)
            {
                Error(owner, "use.parameter", $"{path}.{sharedName}",
                    $"Parameter '{sharedName}' is evaluated once per action use for {action.QualifiedId} before per-target resolution, so it cannot read {targetRead}.");
            }
        }

        List<string> missingParameters = parameters.Where(p => !use.TryGetProperty(p, out _)).ToList();
        if (fromItem && sharedInputNames.Count > 0 && missingParameters.Count > 0
            && use.TryGetProperty("from_item", out JsonElement fromItemEl) && fromItemEl.ValueKind == JsonValueKind.String)
        {
            string itemKind = fromItemEl.GetString()!;
            foreach (Definition item in _rules.OfType(DefinitionTypes.Item))
            {
                if (!item.Json.TryGetProperty("kind", out JsonElement kindEl)
                    || !string.Equals(kindEl.GetString(), itemKind, StringComparison.Ordinal)
                    || !item.Json.TryGetProperty("parameters", out JsonElement itemParams)
                    || itemParams.ValueKind != JsonValueKind.Object
                    || !missingParameters.All(p => itemParams.TryGetProperty(p, out _)))
                {
                    continue;
                }

                foreach (string sharedName in sharedInputNames)
                {
                    if (missingParameters.Contains(sharedName)
                        && _rules.Expressions.TryGetValue((item, $"$.parameters.{sharedName}"), out CompiledExpression? itemParamExpr)
                        && FirstTargetDependentRead(itemParamExpr.Root) is string targetRead)
                    {
                        Error(item, "use.parameter", $"$.parameters.{sharedName}",
                            $"Item parameter '{sharedName}' is evaluated once per action use for {action.QualifiedId} before per-target resolution, so it cannot read {targetRead}.");
                    }
                }
            }
        }
    }

    /// <summary>The element at a path this builder recorded, such as <c>$.actions[0]</c>.</summary>
    internal static JsonElement JsonAt(JsonElement root, string path)
    {
        JsonElement current = root;
        int i = 1;
        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                int end = i + 1;
                while (end < path.Length && path[end] != '.' && path[end] != '[')
                {
                    end++;
                }

                current = current.GetProperty(path[(i + 1)..end]);
                i = end;
            }
            else
            {
                int close = path.IndexOf(']', i);
                current = current[int.Parse(path[(i + 1)..close], System.Globalization.CultureInfo.InvariantCulture)];
                i = close + 1;
            }
        }

        return current;
    }

    /// <summary>Whether an expression reads self.<paramref name="stat"/> directly.</summary>
    private static bool Reads(Expr expr, string stat)
    {
        return expr switch
        {
            PathExpr path => path.Root == "self" && path.Name == stat,
            UnaryExpr unary => Reads(unary.Operand, stat),
            BinaryExpr binary => Reads(binary.Left, stat) || Reads(binary.Right, stat),
            ConditionalExpr conditional => Reads(conditional.Condition, stat) || Reads(conditional.Then, stat) || Reads(conditional.Else, stat),
            CallExpr call => call.Arguments.Any(argument => Reads(argument, stat)),
            _ => false,
        };
    }

    private string StatList(bool attributesOnly) => _rules.StatList(attributesOnly);

    private bool IsInferring(Definition derived) => _inferring.Contains(derived);

    /// <summary>The values a condition's own expressions may read as condition.&lt;name&gt;.</summary>
    private static List<string> ConditionValues(Definition definition)
    {
        return definition.Type == DefinitionTypes.Condition && definition.Json.TryGetProperty("values", out JsonElement values) && values.ValueKind == JsonValueKind.Object
            ? values.EnumerateObject().Select(value => value.Name).ToList()
            : [];
    }

    /// <summary>Returns the first target-dependent read (<c>target.*</c> or target-scoped <c>combat.distance</c>/<c>allies_near</c>/<c>sight</c>) in <paramref name="expr"/>, or null.</summary>
    private static string? FirstTargetDependentRead(Expr expr)
    {
        return expr switch
        {
            PathExpr path when path.Root == "target" => $"target.{path.Name}",
            PathExpr path when path.Root == "combat" && path.Name is "distance" or "allies_near" or "sight" => $"combat.{path.Name}",
            UnaryExpr unary => FirstTargetDependentRead(unary.Operand),
            BinaryExpr binary => FirstTargetDependentRead(binary.Left) ?? FirstTargetDependentRead(binary.Right),
            ConditionalExpr conditional => FirstTargetDependentRead(conditional.Condition) ?? FirstTargetDependentRead(conditional.Then) ?? FirstTargetDependentRead(conditional.Else),
            CallExpr call => call.Arguments.Select(FirstTargetDependentRead).FirstOrDefault(found => found is not null),
            _ => null,
        };
    }

    private static void CollectUseReads(Expr expr, HashSet<string> names)
    {
        switch (expr)
        {
            case PathExpr path when path.Root == "use":
                names.Add(path.Name);
                break;
            case UnaryExpr unary:
                CollectUseReads(unary.Operand, names);
                break;
            case BinaryExpr binary:
                CollectUseReads(binary.Left, names);
                CollectUseReads(binary.Right, names);
                break;
            case ConditionalExpr conditional:
                CollectUseReads(conditional.Condition, names);
                CollectUseReads(conditional.Then, names);
                CollectUseReads(conditional.Else, names);
                break;
            case CallExpr call:
                foreach (Expr argument in call.Arguments)
                {
                    CollectUseReads(argument, names);
                }

                break;
        }
    }

    /// <summary>The parameters an action's expressions may read as use.&lt;name&gt;.</summary>
    private static List<string> UseParameters(Definition definition)
    {
        return definition.Json.TryGetProperty("parameters", out JsonElement parameters) && parameters.ValueKind == JsonValueKind.Array
            ? parameters.EnumerateArray().Select(parameter => parameter.GetString()!).ToList()
            : [];
    }

    private static List<string> SharedParameters(Definition definition)
    {
        return definition.Json.TryGetProperty("shared_parameters", out JsonElement parameters) && parameters.ValueKind == JsonValueKind.Array
            ? parameters.EnumerateArray().Select(parameter => parameter.GetString()!).ToList()
            : [];
    }

    /// <summary>The <c>use.&lt;name&gt;</c> names readable at <paramref name="site"/>: declared parameters plus per-use <c>shared</c> values in declaration/resolution order.</summary>
    private static List<string> UseParametersAt(Definition definition, ExpressionSite site)
    {
        List<string> names = UseParameters(definition);
        if (definition.Type != DefinitionTypes.Action
            || !definition.Json.TryGetProperty("shared", out JsonElement sharedEl)
            || sharedEl.ValueKind != JsonValueKind.Object)
        {
            return names;
        }

        const string SharedPrefix = "$.shared.";
        if (site.JsonPath.StartsWith(SharedPrefix, StringComparison.Ordinal))
        {
            string currentKey = site.JsonPath[SharedPrefix.Length..];
            foreach (JsonProperty prop in sharedEl.EnumerateObject())
            {
                if (string.Equals(prop.Name, currentKey, StringComparison.Ordinal))
                {
                    break;
                }

                if (!names.Contains(prop.Name, StringComparer.Ordinal))
                {
                    names.Add(prop.Name);
                }
            }

            return names;
        }

        if (IsActionResolutionPath(site.JsonPath))
        {
            foreach (JsonProperty prop in sharedEl.EnumerateObject())
            {
                if (!names.Contains(prop.Name, StringComparer.Ordinal))
                {
                    names.Add(prop.Name);
                }
            }
        }

        return names;
    }

    private static bool IsActionResolutionPath(string path) =>
        path is "$.check_bonus" or "$.check_target_bonus"
        || path.StartsWith("$.hit_location.", StringComparison.Ordinal)
        || path.StartsWith("$.location_outcomes.", StringComparison.Ordinal)
        || path.StartsWith("$.outcomes.", StringComparison.Ordinal)
        || path.StartsWith("$.always", StringComparison.Ordinal);

    /// <summary>The named values an authored combat behavior may read as behavior.&lt;name&gt;.</summary>
    private static List<string> BehaviorParameters(Definition definition)
    {
        List<string> names = definition.Type.Name == Domains.Tactics.TacticsBehaviors.Type.Name ? [.. Domains.Tactics.TacticsBehaviors.Values] : [];
        bool hasParameters = definition.Type == DefinitionTypes.CombatBehavior || definition.Type.Name == Domains.Tactics.TacticsBehaviors.Type.Name;
        if (hasParameters && definition.Json.TryGetProperty("parameters", out JsonElement parameters) && parameters.ValueKind == JsonValueKind.Object)
        {
            names.AddRange(parameters.EnumerateObject().Select(parameter => parameter.Name));
        }

        return names;
    }

    private void ExpressionError(Definition definition, ExpressionSite site, string rule, ExpressionException exception)
    {
        Error(definition, rule, site.JsonPath, $"In '{site.Text}' at column {exception.Column}: {exception.Message}");
    }

    private void Error(Definition definition, string rule, string path, string message)
    {
        (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
        _diagnostics.Add(new ModuleDiagnostic(rule, message, module, file, jsonPath));
    }
}
