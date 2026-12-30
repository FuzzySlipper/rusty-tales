using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    /// <summary>Every area names a renderer kind it has the shape for, and only models carry a figure block.</summary>
    private void CheckRenderers()
    {
        foreach (Definition area in _rules.OfType(DefinitionTypes.Area))
        {
            CheckAreaRenderer(area);
            CheckPlaceMeshFiles(area);
            CheckTerrainPageFiles(area);
        }

        foreach (Definition kit in _rules.OfType(Domains.MeshKitDomain.KitType))
        {
            CheckMeshKitFiles(kit);
        }

        foreach (Definition bundle in _rules.OfType(DefinitionTypes.ParahumanBundle))
        {
            CheckParahumanBundle(bundle);
        }

        foreach (Definition asset in _rules.OfType(DefinitionTypes.Asset))
        {
            if (Media.MediaOf(asset) == "sheet" && asset.Json.TryGetProperty("figure", out JsonElement figure))
            {
                CheckSheetFigure(asset, figure);
            }
            else if (Media.MediaOf(asset) != "model" && asset.Json.TryGetProperty("figure", out _))
            {
                Error(asset, "asset.figure", "$.figure", $"\"figure\" is for model assets and directional_stills sheets; this asset is {Media.MediaOf(asset)}.");
            }
        }

        // A prefab draws a figure sheet or a static mesh of its own; a rigged model isn't one of them.
        foreach (((Definition from, string path), Definition target) in _rules.References)
        {
            if (from.Type == DefinitionTypes.Prefab && path.EndsWith(".sprite", StringComparison.Ordinal) && target.Type == DefinitionTypes.Asset && Media.MediaOf(target) == "model")
            {
                Error(from, "prefab.sprite", path, $"{target.QualifiedId} is a model; a prefab's \"sprite\" is a figure sheet. Draw a static model with the prefab's \"mesh\".");
            }
        }
    }

    /// <summary>A sheet's figure block names directional_stills and how many views each pose has; the frames hold whole poses.</summary>
    private void CheckSheetFigure(Definition asset, JsonElement figure)
    {
        if (figure.GetProperty("kind").GetString() != RendererKinds.DirectionalStills)
        {
            Error(asset, "asset.figure", "$.figure", "A sheet's \"figure\" block is for \"kind\": \"directional_stills\"; without one a sheet is drawn as a billboard, or as its VDTM puppet when it names a \"vdtm\".");
            return;
        }

        if (!figure.TryGetProperty("views", out JsonElement viewsJson) || viewsJson.GetInt32() is not (1 or 2 or 4 or 8 or 16))
        {
            Error(asset, "asset.figure", "$.figure.views", "A directional_stills sheet says how many views each pose has, evenly around the figure: 1, 2, 4, 8 or 16.");
            return;
        }

        int views = viewsJson.GetInt32();
        int storedViews = views;
        bool hasViewFrames = figure.TryGetProperty("view_frames", out JsonElement vfJson);
        if (hasViewFrames)
        {
            storedViews = vfJson.GetInt32();
            if (storedViews < 1 || storedViews > views)
            {
                Error(asset, "asset.figure", "$.figure.view_frames", $"view_frames ({storedViews}) must be from 1 to views ({views}).");
                return;
            }
        }

        bool hasMirror = figure.TryGetProperty("mirror", out JsonElement mirrorJson);
        if (hasMirror)
        {
            foreach (JsonProperty entry in mirrorJson.EnumerateObject())
            {
                if (!int.TryParse(entry.Name, out int targetView) || targetView < 0 || targetView >= views)
                {
                    Error(asset, "asset.figure", $"$.figure.mirror.{entry.Name}", $"Mirror key '{entry.Name}' must be a view index from 0 to {views - 1}.");
                }

                int sourceView = entry.Value.GetInt32();
                if (sourceView < 0 || sourceView >= storedViews)
                {
                    Error(asset, "asset.figure", $"$.figure.mirror.{entry.Name}", $"Mirrored source view {sourceView} must be from 0 to {storedViews - 1}.");
                }
            }
        }

        if (asset.Json.TryGetProperty("vdtm", out _))
        {
            Error(asset, "asset.figure", "$.vdtm", "A directional_stills sheet draws its own views; it names no VDTM puppet.");
        }

        if (!_rules.ImageSizes.TryGetValue(asset, out (int Width, int Height) image) || !asset.Json.TryGetProperty("frame_size", out JsonElement frameSize))
        {
            return;
        }

        int frames = asset.Json.TryGetProperty("frame_count", out JsonElement count)
            ? count.GetInt32()
            : image.Width / frameSize[0].GetInt32() * (image.Height / frameSize[1].GetInt32());

        bool hasNonDirectional = asset.Json.TryGetProperty("animations", out JsonElement animations)
            && animations.EnumerateObject().Any(a => a.Value.TryGetProperty("directional", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.False);

        if (frames < storedViews || (!hasNonDirectional && !hasMirror && !hasViewFrames && frames % storedViews != 0))
        {
            Error(asset, "asset.figure", "$.figure.views", $"The sheet has {frames} frames, which isn't a whole number of poses of {storedViews} views each.");
            return;
        }

        if (asset.Json.TryGetProperty("animations", out animations))
        {
            int poses = frames / storedViews;
            foreach (JsonProperty animation in animations.EnumerateObject())
            {
                bool directional = !animation.Value.TryGetProperty("directional", out JsonElement dirEl) || dirEl.GetBoolean();
                JsonElement played = animation.Value.GetProperty("frames");
                int index = 0;
                foreach (JsonElement poseEl in played.EnumerateArray())
                {
                    int pose = poseEl.GetInt32();
                    if (directional)
                    {
                        if (pose < 0 || (pose + 1) * storedViews > frames)
                        {
                            Error(asset, "asset.figure", $"$.animations.{animation.Name}.frames[{index}]", $"Pose {pose} isn't in the directional_stills sheet; poses are 0 to {poses - 1} ({frames} frames across {storedViews} views each).");
                        }
                    }
                    else if (pose < 0 || pose >= frames)
                    {
                        Error(asset, "asset.figure", $"$.animations.{animation.Name}.frames[{index}]", $"Frame {pose} isn't in the sheet; frames are 0 to {frames - 1}.");
                    }

                    index++;
                }
            }
        }
    }

    private void CheckAreaRenderer(Definition area)
    {
        if (!area.Json.TryGetProperty("renderer", out JsonElement renderer))
        {
            return;
        }

        string kind = renderer.GetString()!;
        if (RendererKinds.Find(RendererSubject.Area, kind, _rules.Domains) is null)
        {
            string known = string.Join(", ", RendererKinds.All(_rules.Domains).Where(k => k.Subject == RendererSubject.Area).Select(k => k.Name));
            Error(area, "area.renderer", "$.renderer", $"'{kind}' is not an area renderer kind. Known kinds: {known} (`tales schema renderers`).");
            return;
        }

        // A generated area gets its map or tilemap when its generator runs.
        if (area.Json.TryGetProperty("generate", out _))
        {
            return;
        }

        if (kind == RendererKinds.EdgeWalls && !area.Json.TryGetProperty("map", out _))
        {
            Error(area, "area.renderer", "$.renderer", "The edge_walls renderer builds the area from its \"map\", and this area has none. Add a map, or use \"tilemap\".");
        }
        else if (kind == RendererKinds.Tilemap && !area.Json.TryGetProperty("tilemap", out _))
        {
            Error(area, "area.renderer", "$.renderer", "The tilemap renderer draws the area's \"tilemap\", and this area has none. Add a tilemap, or use \"edge_walls\".");
        }
    }

    /// <summary>A static mesh asset is a binary glTF 2.0 (.glb) prop or item mesh with no sheet/figure fields.</summary>
    private void CheckStaticMesh(Definition asset, ModuleSource source, string file)
    {
        foreach (string field in Media.SheetFields
            .Concat(Media.VisualMaterialFields)
            .Concat(Media.ImageOnlyFields)
            .Append("sampling").Append("fallback").Append("portrait_states").Append("wardrobe_portraits").Append("figure")
            .Where(field => asset.Json.TryGetProperty(field, out _)))
        {
            Error(asset, "asset.mesh", $"$.{field}", $"\"{field}\" is not valid on a static mesh asset (media: \"mesh\").");
        }

        if (!file.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
        {
            Error(asset, "asset.mesh", "$.file", $"'{file}' must be a binary glTF with the .glb extension.");
            return;
        }

        byte[] bytes;
        try
        {
            bytes = source.Read(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error(asset, "asset.file", "$.file", $"Can't read '{file}': {exception.Message}");
            return;
        }

        if (GlbModel.Read(bytes, out string? problem) is null)
        {
            Error(asset, "asset.mesh", "$.file", $"'{file}' {problem}");
        }
    }

    /// <summary>A cube object asset is a packed .cubeobject file produced by `rusty asset cube-objects` with no sheet/image/figure fields.</summary>
    private void CheckCubeObject(Definition asset, ModuleSource source, string file)
    {
        foreach (string field in Media.SheetFields
            .Concat(Media.VisualMaterialFields)
            .Concat(Media.ImageOnlyFields)
            .Append("sampling").Append("fallback").Append("portrait_states").Append("wardrobe_portraits").Append("figure")
            .Where(field => asset.Json.TryGetProperty(field, out _)))
        {
            Error(asset, "asset.cube_object", $"$.{field}", $"\"{field}\" is not valid on a cube object asset (media: \"cube_object\").");
        }

        if (!file.EndsWith(Campaigns.CubeObjectFile.Extension, StringComparison.OrdinalIgnoreCase))
        {
            Error(asset, "asset.cube_object", "$.file", $"'{file}' must be a packed cube object with the {Campaigns.CubeObjectFile.Extension} extension (produced by `rusty asset cube-objects`).");
            return;
        }

        byte[] bytes;
        try
        {
            bytes = source.Read(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error(asset, "asset.file", "$.file", $"Can't read '{file}': {exception.Message}");
            return;
        }

        if (Campaigns.CubeObjectFile.Read(bytes, out string? problem) is not Campaigns.CubeObjectData model)
        {
            Error(asset, "asset.cube_object", "$.file", $"'{file}' {problem}");
            return;
        }

        _rules.CubeObjects[asset] = model;

        HashSet<string> shown = model.Pictures.Select(picture => picture.Shows).ToHashSet(StringComparer.Ordinal);
        HashSet<string> named = asset.Json.TryGetProperty("pictures", out JsonElement pictures) && pictures.ValueKind == JsonValueKind.Object
            ? pictures.EnumerateObject().Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (string name in shown.Except(named))
        {
            Error(asset, "asset.cube_object", "$.pictures", $"'{file}' shows a picture '{name}': name its image, \"pictures\": {{ \"{name}\": \"<image asset>\" }}.");
        }

        foreach (string name in named.Except(shown))
        {
            string has = shown.Count == 0 ? "has no pictures" : $"has only {string.Join(", ", shown.Order(StringComparer.Ordinal).Select(known => $"'{known}'"))}";
            Error(asset, "asset.cube_object", $"$.pictures.{name}", $"'{file}' {has}, so '{name}' is not one of them.");
        }
    }

    /// <summary>A model asset is a glTF 2.0 binary (rigged_glb) or parahuman/1 JSON recipe (parahuman) whose figure block names a model kind.</summary>
    private void CheckModel(Definition asset, ModuleSource source, string file)
    {
        bool hasFigure = asset.Json.TryGetProperty("figure", out JsonElement figure);
        string? kind = hasFigure && figure.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String
            ? kindEl.GetString()
            : null;
        bool isParahuman = kind == RendererKinds.Parahuman;

        foreach (string field in Media.SheetFields
            .Where(f => !(isParahuman && f == "wardrobe"))
            .Concat(Media.VisualMaterialFields)
            .Concat(Media.ImageOnlyFields)
            .Append("sampling").Append("fallback").Append("portrait_states").Append("wardrobe_portraits")
            .Where(field => asset.Json.TryGetProperty(field, out _)))
        {
            Error(asset, "asset.model", $"$.{field}", $"\"{field}\" is for images or sheets; this asset is a model. A model's figure settings go in \"figure\".");
        }

        if (!hasFigure)
        {
            Error(asset, "asset.model", "$", "A model needs a \"figure\" block: its kind (\"rigged_glb\" or \"parahuman\"), how tall it stands and the clips it plays.");
            return;
        }

        if (kind is null || RendererKinds.Find(RendererSubject.Figure, kind, _rules.Domains) is null || kind is RendererKinds.Billboard or RendererKinds.Vdtm or RendererKinds.DirectionalStills)
        {
            string known = string.Join(", ", RendererKinds.All(_rules.Domains).Where(k => k.Subject == RendererSubject.Figure && k.Name is not (RendererKinds.Billboard or RendererKinds.Vdtm or RendererKinds.DirectionalStills)).Select(k => k.Name));
            Error(asset, "asset.figure", "$.figure.kind", $"'{kind}' is not a figure kind that draws a model. Model kinds: {known} (`tales schema renderers`); billboard, vdtm and directional_stills draw sheets.");
        }

        if (isParahuman)
        {
            if (figure.TryGetProperty("palette", out _))
            {
                Error(asset, "asset.figure", "$.figure.palette", "A palette recolours a rigged_glb model's named glTF materials; a parahuman figure has none to recolour.");
            }

            CheckParahumanModel(asset, source, file, figure);
            return;
        }

        if (!file.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
        {
            Error(asset, "asset.model", "$.file", $"'{file}' must be a binary glTF with the .glb extension.");
            return;
        }

        if (!figure.TryGetProperty("height", out JsonElement height))
        {
            Error(asset, "asset.figure", "$.figure", "A model's figure block says how tall it stands: \"height\", in cells.");
        }
        else if (height.GetDouble() <= 0)
        {
            Error(asset, "asset.figure", "$.figure.height", "height must be greater than 0 cells.");
        }

        byte[] bytes;
        try
        {
            bytes = source.Read(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error(asset, "asset.file", "$.file", $"Can't read '{file}': {exception.Message}");
            return;
        }

        if (GlbModel.Read(bytes, out string? problem) is not GlbModel model)
        {
            Error(asset, "asset.model", "$.file", $"'{file}' {problem}");
            return;
        }

        if (kind == RendererKinds.RiggedGlb && model.Skins.Count == 0)
        {
            Error(asset, "asset.model", "$.file", $"'{file}' has no skin; a rigged_glb figure is a skinned mesh, so export it with its armature.");
            return;
        }

        if (figure.TryGetProperty("clips", out JsonElement clips))
        {
            foreach (JsonProperty entry in clips.EnumerateObject())
            {
                string clip = entry.Value.GetProperty("clip").GetString()!;
                if (!model.Animations.Contains(clip))
                {
                    string has = model.Animations.Count == 0 ? "it has no animations" : $"its animations are {string.Join(", ", model.Animations.Select(name => $"'{name}'"))}";
                    Error(asset, "asset.figure", $"$.figure.clips.{entry.Name}.clip", $"'{file}' has no animation '{clip}'; {has}.");
                }
            }
        }

        if (figure.TryGetProperty("sockets", out JsonElement sockets))
        {
            HashSet<string> joints = model.Skins.SelectMany(skin => skin).ToHashSet(StringComparer.Ordinal);
            foreach (JsonProperty entry in sockets.EnumerateObject())
            {
                string joint = entry.Value.GetProperty("joint").GetString()!;
                if (!joints.Contains(joint))
                {
                    Error(asset, "asset.figure", $"$.figure.sockets.{entry.Name}.joint", $"'{file}' has no skin joint '{joint}'; its joints are {string.Join(", ", joints.Select(name => $"'{name}'"))}.");
                }
            }
        }

        if (figure.TryGetProperty("palette", out JsonElement palette))
        {
            CheckPalette(asset, "$.figure.palette", palette, file, model.Materials);
        }
    }

    /// <summary>
    /// A model's palette: each colour is <c>#rrggbb</c>, and each zone is one
    /// some material of the model is in, so a misspelt zone doesn't silently paint nothing.
    /// </summary>
    private void CheckPalette(Definition owner, string path, JsonElement palette, string file, IReadOnlyList<string> materials)
    {
        HashSet<string> zones = materials.Select(FigurePalette.ZoneOf).ToHashSet(StringComparer.Ordinal);
        foreach (JsonProperty entry in palette.EnumerateObject())
        {
            if (FigurePalette.Problem(entry.Value.GetString()!) is string wrong)
            {
                Error(owner, "asset.figure", $"{path}.{entry.Name}", wrong);
            }

            if (!zones.Contains(entry.Name))
            {
                string has = materials.Count == 0 ? "it has no materials" : $"its materials are {string.Join(", ", materials.Select(name => $"'{name}'"))}";
                Error(owner, "asset.figure", $"{path}.{entry.Name}", $"'{file}' has no material in zone '{entry.Name}' (a material named '{entry.Name}' or '{entry.Name}.<anything>'); {has}.");
            }
        }
    }

    /// <summary>Validates a parahuman_bundle definition's module kind, manifest/clip paths, and numeric options.</summary>
    private void CheckParahumanBundle(Definition bundle)
    {
        ModuleKind kind = _manifests[bundle.Module].Kind;
        if (kind == ModuleKind.Ruleset)
        {
            Error(bundle, "parahuman_bundle.module", "$", $"Parahuman bundles are art, so they live in assets, extension or campaign modules; '{bundle.Module}' is a {ModuleKinds.Name(kind)}.");
        }

        CheckParahumanBundleConfig(bundle, bundle.Json, "$");
    }

    private void CheckParahumanBundleConfig(Definition owner, JsonElement config, string basePath)
    {
        if (config.TryGetProperty("base", out JsonElement baseEl) && baseEl.ValueKind == JsonValueKind.String)
        {
            CheckParahumanRelativePath(owner, baseEl.GetString()!, $"{basePath}.base", ".json", "parahuman_bundle.path");
        }

        if (config.TryGetProperty("overlay", out JsonElement overlayEl) && overlayEl.ValueKind == JsonValueKind.String)
        {
            CheckParahumanRelativePath(owner, overlayEl.GetString()!, $"{basePath}.overlay", ".json", "parahuman_bundle.path");
        }

        if (config.TryGetProperty("overlays", out JsonElement overlaysEl) && overlaysEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement item in overlaysEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    CheckParahumanRelativePath(owner, item.GetString()!, $"{basePath}.overlays[{idx}]", ".json", "parahuman_bundle.path");
                }

                idx++;
            }
        }

        if (config.TryGetProperty("clips", out JsonElement clipsEl) && clipsEl.ValueKind == JsonValueKind.String)
        {
            CheckParahumanRelativePath(owner, clipsEl.GetString()!, $"{basePath}.clips", ".glb", "parahuman_bundle.clips");
        }

        if (config.TryGetProperty("skin_texture_size", out JsonElement texEl) && texEl.ValueKind == JsonValueKind.Number && texEl.GetInt32() < 0)
        {
            Error(owner, "parahuman_bundle.skin_texture_size", $"{basePath}.skin_texture_size", "skin_texture_size must be >= 0.");
        }
    }

    private void CheckParahumanRelativePath(Definition owner, string path, string jsonPath, string requiredExtension, string rule)
    {
        string relative = path;
        int colon = path.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0)
        {
            string moduleId = path[..colon];
            relative = path[(colon + 1)..];
            if (string.IsNullOrEmpty(moduleId) || string.IsNullOrEmpty(relative) || relative.Contains(':', StringComparison.Ordinal))
            {
                Error(owner, rule, jsonPath, $"'{path}' must be a clean relative path or 'module:relative/path' with forward slashes.");
                return;
            }

            if (!_rules.VisibleModules.TryGetValue(owner.Module, out HashSet<string>? visible) || !visible.Contains(moduleId))
            {
                Error(owner, rule, jsonPath, $"Module '{moduleId}' in '{path}' is not declared in '{owner.Module}' requires.");
                return;
            }
        }

        if (relative.Split('/').Any(part => part is "" or "." or "..") || relative.Contains('\\', StringComparison.Ordinal))
        {
            Error(owner, rule, jsonPath, $"'{path}' must be a clean relative path or 'module:relative/path' with forward slashes.");
            return;
        }

        if (!relative.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase))
        {
            Error(owner, rule, jsonPath, $"'{path}' must end with '{requiredExtension}'.");
        }
    }

    /// <summary>Validates a model asset with figure.kind == "parahuman": JSON parahuman/1 recipe, bundle reference/config, and optional wardrobe.</summary>
    private void CheckParahumanModel(Definition asset, ModuleSource source, string file, JsonElement figure)
    {
        if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            Error(asset, "asset.parahuman", "$.file", $"'{file}' must be a parahuman/1 JSON recipe (.parahuman.json or .json).");
            return;
        }

        if (figure.TryGetProperty("height", out JsonElement height) && height.GetDouble() <= 0)
        {
            Error(asset, "asset.figure", "$.figure.height", "height must be greater than 0 cells.");
        }

        if (figure.TryGetProperty("skin_texture_size", out JsonElement texEl) && texEl.ValueKind == JsonValueKind.Number && texEl.GetInt32() < 0)
        {
            Error(asset, "asset.figure", "$.figure.skin_texture_size", "skin_texture_size must be >= 0.");
        }

        bool hasBundleRef = figure.TryGetProperty("parahuman_bundle", out _);
        bool hasInlineBundle = figure.TryGetProperty("bundle", out JsonElement inlineBundle);
        if (!hasBundleRef && !hasInlineBundle)
        {
            Error(asset, "asset.figure", "$.figure", "A parahuman figure must name either \"parahuman_bundle\" (referencing a parahuman_bundle definition) or an inline \"bundle\" block.");
        }

        if (hasInlineBundle)
        {
            CheckParahumanBundleConfig(asset, inlineBundle, "$.figure.bundle");
        }

        CheckWardrobe(asset);

        byte[] bytes;
        try
        {
            bytes = source.Read(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error(asset, "asset.file", "$.file", $"Can't read '{file}': {exception.Message}");
            return;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                Error(asset, "asset.parahuman", "$.file", $"'{file}' must be a JSON object with \"schema\": \"parahuman/1\".");
                return;
            }

            if (!doc.RootElement.TryGetProperty("schema", out JsonElement schemaEl)
                || schemaEl.ValueKind != JsonValueKind.String
                || !string.Equals(schemaEl.GetString(), "parahuman/1", StringComparison.Ordinal))
            {
                Error(asset, "asset.parahuman", "$.file", $"'{file}' must declare \"schema\": \"parahuman/1\".");
            }
        }
        catch (JsonException exception)
        {
            Error(asset, "asset.parahuman", "$.file", $"'{file}' is not valid JSON: {exception.Message}");
        }
    }

    private void CheckMeshKitFiles(Definition kit)
    {
        if (!_readFiles)
        {
            return;
        }

        ModuleSource source = _manifests[kit.Module].Source;
        foreach (JsonProperty piece in kit.Json.GetProperty("pieces").EnumerateObject())
        {
            string basePath = $"$.pieces.{piece.Name}";
            CheckKitMeshFile(kit, source, $"{basePath}.mesh", piece.Value.GetProperty("mesh").GetString()!);
            if (piece.Value.TryGetProperty("variants", out JsonElement variants))
            {
                int index = 0;
                foreach (JsonElement variant in variants.EnumerateArray())
                {
                    CheckKitMeshFile(kit, source, $"{basePath}.variants[{index}]", variant.GetString()!);
                    index++;
                }
            }
        }
    }

    private void CheckKitMeshFile(Definition kit, ModuleSource source, string path, string file)
    {
        if (file.Split('/').Any(part => part is "" or "." or "..") || file.Contains('\\', StringComparison.Ordinal) || file.Contains(':', StringComparison.Ordinal))
        {
            Error(kit, "mesh_kit.mesh", path, $"'{file}' must be a relative path inside the module, with forward slashes.");
        }
        else if (InSource(file))
        {
            Error(kit, "mesh_kit.mesh", path, SourceProblem(file));
        }
        else if (source.Excludes(file))
        {
            Error(kit, "mesh_kit.mesh", path, ExcludedProblem(file));
        }
        else if (!file.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
        {
            Error(kit, "mesh_kit.mesh", path, $"Mesh kit piece '{file}' must be a binary glTF (.glb) file.");
        }
        else if (!source.Contains(file))
        {
            Error(kit, "mesh_kit.mesh", path, $"There is no mesh file '{file}' in module '{kit.Module}' ({source.PathOf(file)}).");
        }
        else
        {
            byte[] bytes;
            try
            {
                bytes = source.Read(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Error(kit, "mesh_kit.mesh", path, $"Can't read '{file}': {exception.Message}");
                return;
            }

            if (GlbModel.Read(bytes, out string? problem) is null)
            {
                Error(kit, "mesh_kit.mesh", path, $"Mesh kit piece '{file}' {problem}");
            }
        }
    }

    private void CheckPlaceMeshFiles(Definition area)
    {
        if (!_readFiles)
        {
            return;
        }

        ModuleSource source = _manifests[area.Module].Source;
        if (Domains.PlaceMeshSectors.ManifestPathOf(area, out string manifestJsonPath) is string manifestFile)
        {
            LoadSectorManifest(area, source, manifestJsonPath, manifestFile);
        }

        if (!area.Json.TryGetProperty("place_mesh", out JsonElement pm))
        {
            return;
        }

        if (pm.TryGetProperty("mesh", out JsonElement rootMesh) && rootMesh.ValueKind == JsonValueKind.String)
        {
            LoadPlaceMeshBinary(area, source, "$.place_mesh.mesh", rootMesh.GetString()!);
        }

        if (pm.TryGetProperty("objects", out JsonElement objectsEl))
        {
            int idx = 0;
            foreach (JsonElement obj in objectsEl.EnumerateArray())
            {
                if (obj.TryGetProperty("mesh", out JsonElement objMesh) && objMesh.ValueKind == JsonValueKind.String)
                {
                    LoadPlaceMeshBinary(area, source, $"$.place_mesh.objects[{idx}].mesh", objMesh.GetString()!);
                }

                idx++;
            }
        }
    }

    private void LoadSectorManifest(Definition area, ModuleSource source, string path, string file)
    {
        if (file.Split('/').Any(part => part is "" or "." or "..") || file.Contains('\\', StringComparison.Ordinal) || file.Contains(':', StringComparison.Ordinal))
        {
            Error(area, "area.sectors", path, $"'{file}' must be a relative path inside the module, with forward slashes.");
            return;
        }

        if (InSource(file))
        {
            Error(area, "area.sectors", path, SourceProblem(file));
            return;
        }

        if (source.Excludes(file))
        {
            Error(area, "area.sectors", path, ExcludedProblem(file));
            return;
        }

        if (!source.Contains(file))
        {
            Error(area, "area.sectors", path, $"There is no sector manifest file '{file}' in module '{area.Module}' ({source.PathOf(file)}).");
            return;
        }

        byte[] bytes;
        try
        {
            bytes = source.Read(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error(area, "area.sectors", path, $"Can't read '{file}': {exception.Message}");
            return;
        }

        Domains.SectorManifest? manifest = Domains.PlaceMeshSectors.ReadManifest(bytes, file, out string? manifestError);
        if (manifest is null)
        {
            Error(area, "area.sectors", path, manifestError ?? $"Invalid sector manifest '{file}'.");
            return;
        }

        // Apply optional area.place_mesh overrides when present.
        int? sectorSizeOverride = null;
        int? activeRadiusOverride = null;
        int? hysteresisOverride = null;
        if (area.Json.TryGetProperty("place_mesh", out JsonElement pm) && pm.ValueKind == JsonValueKind.Object)
        {
            if (pm.TryGetProperty("sector_size", out JsonElement ssEl) && ssEl.ValueKind == JsonValueKind.Number)
            {
                sectorSizeOverride = ssEl.GetInt32();
                if (sectorSizeOverride <= 0)
                {
                    Error(area, "area.sectors", "$.place_mesh.sector_size", "sector_size must be > 0.");
                }
            }

            if (pm.TryGetProperty("active_radius", out JsonElement arEl) && arEl.ValueKind == JsonValueKind.Number)
            {
                activeRadiusOverride = arEl.GetInt32();
                if (activeRadiusOverride < 0)
                {
                    Error(area, "area.sectors", "$.place_mesh.active_radius", "active_radius must be >= 0.");
                }
            }

            if (pm.TryGetProperty("hysteresis_radius", out JsonElement hrEl) && hrEl.ValueKind == JsonValueKind.Number)
            {
                hysteresisOverride = hrEl.GetInt32();
                int minHyst = (activeRadiusOverride ?? manifest.ActiveRadius) + 1;
                if (hysteresisOverride < minHyst)
                {
                    Error(area, "area.sectors", "$.place_mesh.hysteresis_radius", $"hysteresis_radius must be at least active_radius + 1 ({minHyst}).");
                }
            }
        }

        // Verify referenced sector payload files exist in the module (without decoding binary meshes eagerly).
        foreach (Domains.SectorEntry entry in manifest.Sectors)
        {
            foreach (string? rel in new[] { entry.PrMesh, entry.Cutaways, entry.Cells })
            {
                if (string.IsNullOrWhiteSpace(rel))
                {
                    continue;
                }

                if (rel.Split('/').Any(part => part is "" or "." or "..") || rel.Contains('\\', StringComparison.Ordinal) || rel.Contains(':', StringComparison.Ordinal))
                {
                    Error(area, "area.sectors", path, $"Sector ({entry.Sx},{entry.Sy}) references invalid relative path '{rel}'.");
                    return;
                }

                if (!source.Contains(rel))
                {
                    Error(area, "area.sectors", path, $"Sector ({entry.Sx},{entry.Sy}) references missing file '{rel}' in module '{area.Module}'.");
                    return;
                }
            }
        }

        _rules.SectorManifests[area] = manifest.WithOverrides(sectorSizeOverride, activeRadiusOverride, hysteresisOverride);
    }

    private void CheckTerrainPageFiles(Definition area)
    {
        if (!_readFiles)
        {
            return;
        }

        if (!area.Json.TryGetProperty("terrain", out JsonElement terrain) || terrain.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        ModuleSource source = _manifests[area.Module].Source;

        if (terrain.TryGetProperty("heights", out JsonElement heights)
            && heights.ValueKind == JsonValueKind.Object
            && heights.TryGetProperty("pages", out JsonElement heightPages)
            && heightPages.ValueKind == JsonValueKind.Object)
        {
            CheckTerrainPageGridFiles(area, source, "$.terrain.heights.pages", heightPages);
        }

        if (terrain.TryGetProperty("ground_map_pages", out JsonElement groundPages)
            && groundPages.ValueKind == JsonValueKind.Object)
        {
            CheckTerrainPageGridFiles(area, source, "$.terrain.ground_map_pages", groundPages);
        }
    }

    private void CheckTerrainPageGridFiles(Definition area, ModuleSource source, string path, JsonElement pages)
    {
        if (!pages.TryGetProperty("pattern", out JsonElement patternEl) || patternEl.ValueKind != JsonValueKind.String
            || !pages.TryGetProperty("grid", out JsonElement gridEl) || gridEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        string pattern = patternEl.GetString()!;
        int gx = gridEl[0].GetInt32();
        int gy = gridEl[1].GetInt32();
        if (gx <= 0 || gy <= 0 || !pattern.Contains("{x}", StringComparison.Ordinal) || !pattern.Contains("{y}", StringComparison.Ordinal))
        {
            return;
        }

        if (pattern.Split('/').Any(part => part is "" or "." or "..") || pattern.Contains('\\', StringComparison.Ordinal) || pattern.Contains(':', StringComparison.Ordinal))
        {
            Error(area, "area.terrain", $"{path}.pattern", $"'{pattern}' must be a relative path inside the module, with forward slashes.");
            return;
        }

        if (InSource(pattern))
        {
            Error(area, "area.terrain", $"{path}.pattern", SourceProblem(pattern));
            return;
        }

        for (int py = 0; py < gy; py++)
        {
            for (int px = 0; px < gx; px++)
            {
                string file = pattern
                    .Replace("{x}", px.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    .Replace("{y}", py.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
                if (source.Excludes(file))
                {
                    Error(area, "area.terrain", $"{path}.pattern", ExcludedProblem(file));
                    return;
                }

                if (!source.Contains(file))
                {
                    Error(area, "area.terrain", $"{path}.pattern", $"Missing terrain page ({px}, {py}) file '{file}' in module '{area.Module}' ({source.PathOf(file)}).");
                    return;
                }
            }
        }
    }

    private void LoadPlaceMeshBinary(Definition area, ModuleSource source, string path, string file)
    {
        if (file.Split('/').Any(part => part is "" or "." or "..") || file.Contains('\\', StringComparison.Ordinal) || file.Contains(':', StringComparison.Ordinal))
        {
            Error(area, "area.place_mesh", path, $"'{file}' must be a relative path inside the module, with forward slashes.");
        }
        else if (InSource(file))
        {
            Error(area, "area.place_mesh", path, SourceProblem(file));
        }
        else if (source.Excludes(file))
        {
            Error(area, "area.place_mesh", path, ExcludedProblem(file));
        }
        else if (!source.Contains(file))
        {
            Error(area, "area.place_mesh", path, $"There is no place mesh file '{file}' in module '{area.Module}' ({source.PathOf(file)}).");
        }
        else
        {
            byte[] bytes;
            try
            {
                bytes = source.Read(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Error(area, "area.place_mesh", path, $"Can't read '{file}': {exception.Message}");
                return;
            }

            try
            {
                _rules.PlaceMeshes[(area, path)] = Domains.PlaceMeshBinary.Read(bytes, file);
            }
            catch (InvalidDataException invalid)
            {
                Error(area, "area.place_mesh", path, invalid.Message);
            }
        }
    }
}
