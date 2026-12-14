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
        }

        foreach (Definition kit in _rules.OfType(Domains.MeshKitDomain.KitType))
        {
            CheckMeshKitFiles(kit);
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

    /// <summary>A model asset is a glTF 2.0 binary whose figure block names a model kind, and whose clips and sockets are in it.</summary>
    private void CheckModel(Definition asset, ModuleSource source, string file)
    {
        foreach (string field in Media.SheetFields.Append("regions").Append("sampling").Append("fallback").Append("portrait_states").Append("wardrobe_portraits").Where(field => asset.Json.TryGetProperty(field, out _)))
        {
            Error(asset, "asset.model", $"$.{field}", $"\"{field}\" is for images or sheets; this asset is a model. A model's figure settings go in \"figure\".");
        }

        if (!file.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
        {
            Error(asset, "asset.model", "$.file", $"'{file}' must be a binary glTF with the .glb extension.");
            return;
        }

        if (!asset.Json.TryGetProperty("figure", out JsonElement figure))
        {
            Error(asset, "asset.model", "$", "A model needs a \"figure\" block: its kind (\"rigged_glb\"), how tall it stands and the clips it plays.");
            return;
        }

        string kind = figure.GetProperty("kind").GetString()!;
        if (RendererKinds.Find(RendererSubject.Figure, kind, _rules.Domains) is null || kind is RendererKinds.Billboard or RendererKinds.Vdtm or RendererKinds.DirectionalStills)
        {
            string known = string.Join(", ", RendererKinds.All(_rules.Domains).Where(k => k.Subject == RendererSubject.Figure && k.Name is not (RendererKinds.Billboard or RendererKinds.Vdtm or RendererKinds.DirectionalStills)).Select(k => k.Name));
            Error(asset, "asset.figure", "$.figure.kind", $"'{kind}' is not a figure kind that draws a model. Model kinds: {known} (`tales schema renderers`); billboard, vdtm and directional_stills draw sheets.");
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
        if (!_readFiles || !area.Json.TryGetProperty("place_mesh", out JsonElement pm))
        {
            return;
        }

        ModuleSource source = _manifests[area.Module].Source;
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
