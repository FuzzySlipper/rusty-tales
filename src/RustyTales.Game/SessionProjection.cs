using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Inference;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Game;

/// <summary>
/// The debug readout of a <see cref="GameSession"/>: what the DOM companion
/// shows and the choices it can claim intents for. Built as JSON, then
/// copied into the Engine's structured UI value.
/// </summary>
internal static partial class SessionProjection
{
    /// <param name="imageUrls">Where the panels can show an image asset of a module set, when it can be shown.</param>
    /// <param name="fontUrls">Where the panels can load a custom font asset of a module set via Engine UiFontRequest.</param>
    /// <param name="options">Optional controls omitting expensive agent-only text maps and local navigation for the live DOM UI.</param>
    public static JsonObject Build(
        GameSession session,
        Func<ModuleSet, Definition, string?>? imageUrls = null,
        Func<ModuleSet, Definition, string?>? fontUrls = null,
        ProjectionOptions? options = null)
    {
        List<(string Key, JsonNode? Value)> fields = new(64);
        BuildFields(
            session,
            imageUrls ?? NoAssetUrl,
            fontUrls ?? NoAssetUrl,
            options ?? ProjectionOptions.Full,
            clone: true,
            enrichCamera: null,
            fields,
            out List<(string Key, JsonNode? Value)>? sliceFields);

        JsonObject projection = new();
        foreach ((string key, JsonNode? value) in fields)
        {
            if (key == "slices" && sliceFields is not null)
            {
                JsonObject slices = new();
                foreach ((string sliceKey, JsonNode? sliceValue) in sliceFields)
                {
                    slices[sliceKey] = sliceValue;
                }

                projection[key] = slices;
            }
            else
            {
                projection[key] = value;
            }
        }

        return projection;
    }

    /// <summary>
    /// Builds the Engine <see cref="UiValue"/> projection directly from cached JSON slices without deep-cloning
    /// unchanged slices or allocating temporary JSON trees for the root object (#12774).
    /// </summary>
    public static UiValue BuildUiValue(
        GameSession session,
        Func<ModuleSet, Definition, string?>? imageUrls = null,
        Func<ModuleSet, Definition, string?>? fontUrls = null,
        ProjectionOptions? options = null,
        Action<JsonObject>? enrichCamera = null,
        IReadOnlyList<(string Key, JsonNode? Value)>? extraFields = null)
    {
        SessionProjectionCache cache = session.ProjectionCache;
        List<(string Key, JsonNode? Value)> fields = new(64);
        BuildFields(
            session,
            imageUrls ?? NoAssetUrl,
            fontUrls ?? NoAssetUrl,
            options ?? ProjectionOptions.ForUi,
            clone: false,
            enrichCamera: enrichCamera,
            fields,
            out List<(string Key, JsonNode? Value)>? sliceFields);

        if (extraFields is not null)
        {
            for (int i = 0; i < extraFields.Count; i++)
            {
                fields.Add(extraFields[i]);
            }
        }

        UiValueBuilder builder = new(
            Math.Max(256, cache.LastUiNodes),
            Math.Max(256, cache.LastUiEdges),
            Math.Max(4096, cache.LastUiText));
        UiValue result = builder.BuildRoot(fields, sliceFields);
        cache.LastUiNodes = builder.NodeCount;
        cache.LastUiEdges = builder.EdgeCount;
        cache.LastUiText = builder.TextLength;
        return result;
    }

    private static void BuildFields(
        GameSession session,
        Func<ModuleSet, Definition, string?> imageUrls,
        Func<ModuleSet, Definition, string?> fontUrls,
        ProjectionOptions opts,
        bool clone,
        Action<JsonObject>? enrichCamera,
        List<(string Key, JsonNode? Value)> fields,
        out List<(string Key, JsonNode? Value)>? sliceFields)
    {
        sliceFields = null;
        SessionProjectionCache cache = session.ProjectionCache;
        Func<Definition, string?> imageUrl = asset => session.Set is ModuleSet set ? imageUrls(set, asset) : null;

        void Set(string key, JsonNode? value) => fields.Add((key, value));

        Set("screen", session.Screen.ToString().ToLowerInvariant());
        Set("status", Status(session));
        Set("notes", Strings(session.Notes));
        Set("skin", cache.GetOrBuildSkin(
            session.ActiveSkin,
            imageUrls,
            fontUrls,
            (skinSet, skin) => Skin(skinSet, skin, asset => imageUrls(skinSet, asset), asset => fontUrls(skinSet, asset)),
            clone));
        // The panels' proportions in force, the player's own over the skin's.
        Set("layout", new JsonObject(session.Layout.Select(part => KeyValuePair.Create(part.Key, (JsonNode?)part.Value))));
        Set("verboseJournal", session.VerboseJournal);
        Set("helpers", HelpersProjection(session));
        Set("movementMode", session.EffectiveMovementMode);
        Set("stepStride", session.EffectiveStepStride);
        Set("turnStepDegrees", session.EffectiveTurnStepDegrees);
        Set("controls", ControlsProjection(session));
        Set("modules", cache.GetOrBuildModules(session.Installer, () => Modules(session.Installer), clone));
        Set("workbench", Workbench(session));
        // Hosted / companion play: seats, who plays what and the leader, local table chat, and which member this player is.
        Set("table", session.Table?.ToJson());
        Set("tableChat", session.Table is null
            ? null
            : new JsonArray(session.TableChat.Select(line => (JsonNode)new JsonObject
            {
                ["seq"] = line.Sequence,
                ["member"] = line.Member,
                ["from"] = line.From,
                ["text"] = line.Text,
                ["state"] = "sent",
            }).ToArray()));
        Set("you", session.Table is null ? null : session.LocalMember);
        Set("waiting", session.Table?.Waiting(session));
        Set("pendingTurn", session.Wake.Observe(session).ToJson());
        Set("campaigns", cache.GetOrBuildCampaigns(
            session.Campaigns,
            () => new JsonArray(session.Campaigns.Select(campaign => (JsonNode)new JsonObject
            {
                ["bundle"] = campaign.Bundle,
                ["id"] = campaign.Id,
                ["title"] = campaign.Title,
                ["version"] = campaign.Version.ToString(),
                ["ruleset"] = campaign.Ruleset,
                ["provenance"] = campaign.Provenance,
                ["extensions"] = new JsonArray(campaign.Extensions.Select(extension => (JsonNode)new JsonObject
                {
                    ["id"] = extension.Id,
                    ["title"] = extension.Title,
                    ["version"] = extension.Version.ToString(),
                }).ToArray()),
            }).ToArray()),
            clone));

        // Only active gameplay (play/combat) locks or confines the cursor; Title and CampaignTitle keep it free.
        Set("cursorMode", session.Screen is Screen.Play or Screen.Combat
            && session.Campaign is { } cursorCampaign
            && cursorCampaign.Json.TryGetProperty("rendering", out JsonElement rendering)
            && rendering.TryGetProperty("cursor", out JsonElement cursor)
            ? cursor.GetString()
            : "unlocked");

        if (session.Screen != Screen.Title)
        {
            Set("seed", session.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Set("extensions", new JsonArray(session.Set!.Extensions.Select(id => (JsonNode)id).ToArray()));
            Set("hasTitleScreen", session.HasTitleScreen);
        }

        if (session.Screen == Screen.CampaignTitle && session.Rules is RuleSet titleRules && session.Campaign is Definition titleCampaign)
        {
            Set("campaignName", titleCampaign.Name);
            Set("titleScreen", BuildTitleScreen(session, titleRules, titleCampaign, imageUrl));
        }

        if (session.Screen == Screen.Combat)
        {
            Set("fight", LiveFight(session, session.Combat!, imageUrl));
            if (session.Runner is CampaignRunner combatRunner)
            {
                Set("journal", BuildJournal(combatRunner));
            }
        }

        if (session.Screen == Screen.Play)
        {
            CampaignRunner runner = session.Runner!;
            CampaignState state = runner.State;
            RuleSet playRules = session.Rules!;
            long gameplayEpoch = cache.ResolveGameplayEpoch(session, runner, out ulong partySig, out ulong inventorySig, out long mapEpoch);
            bool isDark = runner.Grid.IsDarkAtParty();
            ContinuousPoseState? activeContPose = ContinuousWorldDomain.Find(state.Domains) is { Active: true } cp && cp.Area == state.Area
                ? cp
                : null;
            bool isContinuous = activeContPose is not null;
            long contPoseHash = SessionProjectionCache.HashContinuousPose(activeContPose);
            TacticsState? tacticsStateForCache = TacticsDomain.Find(state.Domains);
            long tacticsVisualVersion = SessionProjectionCache.HashTactics(tacticsStateForCache, state.Area, state.Clock.PresentMs);
            long activeTacticalTimerMs = SessionProjectionCache.ActiveTacticalTimerMs(tacticsStateForCache, state.Area, state.Clock.PresentMs);

            AreaLighting GetLighting() => cache.GetOrBuildLighting(mapEpoch, () => runner.Lighting.EvaluateLighting());
            AreaMapVisibility GetMapVisibility() => cache.GetOrBuildMapVisibility(mapEpoch, state.Area, () => runner.Lighting.EvaluateMapVisibility(state.Area, GetLighting()));

            Definition? partySprite = runner.Grid.ActivePartySprite();
            JsonObject positionObj = new()
            {
                ["area"] = state.Area.QualifiedId,
                ["name"] = state.Area.Name,
                ["view"] = AutoTiler.ViewOf(state.Area),
                ["x"] = state.X,
                ["y"] = state.Y,
                ["facing"] = Facings.Name(state.Facing),
                ["dark"] = isDark,
                ["antimagic"] = runner.Grid.IsAntiMagicAtParty(),
                ["partySprite"] = partySprite is not null ? Picture(playRules, partySprite, imageUrl) : null,
                ["partySpriteId"] = partySprite?.QualifiedId,
                ["transport"] = state.Transport?.QualifiedId,
                ["cutawayRoofs"] = new JsonArray(runner.Grid.ActiveCutawayRoofs(state.Area).Select(id => (JsonNode)id).ToArray()),
            };
            if (activeContPose is not null)
            {
                positionObj["continuous"] = true;
                positionObj["x"] = activeContPose.X;
                positionObj["y"] = activeContPose.Y;
                positionObj["z"] = activeContPose.Z;
                positionObj["yaw"] = activeContPose.Yaw;
                positionObj["pitch"] = activeContPose.Pitch;
                positionObj["grounded"] = activeContPose.Grounded;
                positionObj["flying"] = activeContPose.Flying;
                positionObj["surface"] = activeContPose.SurfaceId;
                positionObj["stepStride"] = ContinuousAreaConfig.ResolveStepStride(state.Area, state.Campaign);
            }

            Set("position", positionObj);
            Set("vision", new JsonObject
            {
                ["infravision"] = state.Features.HasVision("infravision", out _),
                ["xray"] = state.Features.HasVision("xray", out _),
                ["revealHidden"] = state.Features.HasVision("reveal_hidden", out _),
                ["remoteView"] = state.Features.RemoteView is RemoteViewState rv
                    ? new JsonObject
                    {
                        ["area"] = rv.AreaId,
                        ["x"] = rv.X,
                        ["y"] = rv.Y,
                        ["facing"] = Facings.Name(rv.Facing),
                        ["movesLeft"] = rv.MovesLeft,
                    }
                    : null,
            });

            (JsonObject lightingJson, string? mapStr, JsonObject? mapFogJson, JsonObject? terrainMapJson, JsonObject? localNavJson, JsonObject? skyJson) =
                cache.GetOrBuildMapAndLighting(mapEpoch, runner, isDark, opts, () =>
                {
                    AreaLighting lighting = GetLighting();
                    JsonObject lJson = new()
                    {
                        ["hasLighting"] = lighting.HasLighting,
                        ["ambient"] = Math.Round(lighting.Ambient, 3),
                        ["tint"] = lighting.Tint,
                        ["radius"] = lighting.EffectiveRadius,
                        ["hasTorch"] = lighting.HasTorch,
                        ["los"] = lighting.LineOfSight,
                    };

                    bool computeTextMap = opts.IncludeTextMap && (!isContinuous || opts.IncludeTextMapInContinuous);
                    string? renderedMap = null;
                    JsonObject? renderedFog = null;
                    JsonObject? renderedTerrain = null;
                    JsonObject? renderedLocalNav = null;
                    if (computeTextMap || opts.IncludeTerrainMap || opts.IncludeLocalNav)
                    {
                        AreaMapVisibility mapVisibility = GetMapVisibility();
                        if (computeTextMap)
                        {
                            renderedMap = runner.Lighting.RenderPlayerMap(mapVisibility);
                            renderedFog = MapFog(runner, mapVisibility);
                        }

                        if (opts.IncludeTerrainMap
                            && (runner.Lighting.RenderPlayerTerrainMap(mapVisibility)
                                ?? runner.Lighting.RenderPlayerGridTerrainMap(mapVisibility)) is PlayerTerrainMap terrainMap)
                        {
                            JsonObject terrainObj = new()
                            {
                                ["width"] = terrainMap.Width,
                                ["height"] = terrainMap.Height,
                                ["wrap"] = terrainMap.Wrap,
                                ["party"] = new JsonObject
                                {
                                    ["x"] = terrainMap.PartyX,
                                    ["y"] = terrainMap.PartyY,
                                    ["facing"] = Facings.Name(terrainMap.PartyFacing),
                                },
                                ["rows"] = new JsonArray(terrainMap.Rows.Select(r => (JsonNode)r).ToArray()),
                                ["legend"] = new JsonObject(terrainMap.Legend.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
                            };
                            if (terrainMap.FullWidth > terrainMap.Width || terrainMap.FullHeight > terrainMap.Height)
                            {
                                terrainObj["originX"] = terrainMap.OriginX;
                                terrainObj["originY"] = terrainMap.OriginY;
                                terrainObj["fullWidth"] = terrainMap.FullWidth;
                                terrainObj["fullHeight"] = terrainMap.FullHeight;
                            }

                            if (terrainMap.EdgeMasks is not null)
                            {
                                terrainObj["edgeMasks"] = new JsonArray(terrainMap.EdgeMasks.Select(r => (JsonNode)r).ToArray());
                            }

                            if (terrainMap.DoorMasks is not null)
                            {
                                terrainObj["doorMasks"] = new JsonArray(terrainMap.DoorMasks.Select(r => (JsonNode)r).ToArray());
                            }

                            renderedTerrain = terrainObj;
                        }

                        if (opts.IncludeLocalNav && runner.Lighting.EvaluateLocalNav(mapVisibility, lighting) is PlayerLocalNav localNav)
                        {
                            renderedLocalNav = new JsonObject
                            {
                                ["summary"] = localNav.FormatSummary(),
                                ["exits"] = new JsonArray(localNav.Exits.Select(e => (JsonNode)new JsonObject
                                {
                                    ["direction"] = e.Direction,
                                    ["kind"] = e.Kind,
                                    ["passable"] = e.Passable,
                                    ["runLength"] = e.RunLength,
                                    ["endsAt"] = e.EndsAt,
                                    ["nextTile"] = e.NextTile,
                                }).ToArray()),
                                ["frontiers"] = new JsonArray(localNav.Frontiers.Select(f => (JsonNode)new JsonObject
                                {
                                    ["firstStep"] = f.FirstStep,
                                    ["distance"] = f.Distance,
                                    ["x"] = f.FrontierX,
                                    ["y"] = f.FrontierY,
                                    ["count"] = f.FrontierCount,
                                }).ToArray()),
                                ["deadEndDirections"] = new JsonArray(localNav.DeadEndDirections.Select(d => (JsonNode)d).ToArray()),
                                ["landmarks"] = new JsonArray(localNav.Landmarks.Select(l => (JsonNode)new JsonObject
                                {
                                    ["kind"] = l.Kind,
                                    ["id"] = l.Id,
                                    ["name"] = l.Name,
                                    ["x"] = l.X,
                                    ["y"] = l.Y,
                                    ["dx"] = l.Dx,
                                    ["dy"] = l.Dy,
                                    ["distance"] = l.Distance,
                                    ["bearing"] = l.Bearing,
                                    ["hint"] = l.Hint,
                                }).ToArray()),
                            };
                        }
                    }

                    AreaSky sky = runner.Lighting.EvaluateSky(state.Area);
                    JsonObject? sJson = sky.HasSky
                        ? new JsonObject
                        {
                            ["color"] = sky.Color,
                            ["horizon"] = sky.Horizon,
                        }
                        : null;
                    return (lJson, renderedMap, renderedFog, renderedTerrain, renderedLocalNav, sJson);
                },
                clone);

            Set("map", mapStr);
            Set("mapFog", mapFogJson);
            Set("terrainMap", terrainMapJson);
            Set("localNav", localNavJson);

            ClockStatus clockStatus = runner.GetClockStatus(externalHold: session.OverlayOpen || session.InventoryMember is not null || session.ScenePreparing);
            Set("clock", new JsonObject
            {
                ["mode"] = clockStatus.Mode,
                ["stepMs"] = state.Clock.StepMs,
                ["step"] = state.Clock.Step,
                ["elapsedMs"] = state.Clock.PresentMs,
                ["paused"] = clockStatus.Paused,
                ["superhot"] = clockStatus.Superhot,
                ["superhotActive"] = clockStatus.Active,
                ["superhotActionMs"] = clockStatus.SuperhotActionMs,
                ["holding"] = clockStatus.Holding,
                ["advancing"] = clockStatus.Advancing,
                ["held"] = new JsonArray(runner.HeldInputs.Order(StringComparer.Ordinal).Select(input => (JsonNode)input).ToArray()),
            });

            double cameraFov = session.FieldOfViewOverride is double fovOverride
                ? Math.Clamp(fovOverride, 30.0, 130.0)
                : ContinuousAreaConfig.ResolveFov(state.Area, state.Campaign);
            (JsonObject cameraJson, JsonObject? viewmodelJson) = cache.GetOrBuildCameraAndViewmodel(
                gameplayEpoch,
                state.Area,
                contPoseHash,
                tacticsVisualVersion,
                runner.HeldInputs,
                cameraFov,
                activeTacticalTimerMs,
                imageUrls,
                () =>
                {
                    string cameraControls = ContinuousAreaConfig.ResolveControls(state.Area, state.Campaign);
                    string? primaryAction = ResolvePrimaryAction(runner, state);
                    bool primaryActionHoldWindup = TacticsDomain.IsActionHoldWindup(runner.Rules, state.Area, primaryAction);
                    (bool holdingWindup, double actionCharge) = TacticsDomain.LeaderHoldState(runner);
                    WorldCameraSpec worldCam = WorldCameraDomain.ResolveFor(runner);
                    string? activeHotbarSlot = TacticsDomain.ActiveLeader(state) is Character activeLeaderForSlot
                        ? HotbarDomain.ResolveActiveSlot(runner.Rules, state, activeLeaderForSlot, out _)
                        : null;
                    JsonObject cam = new()
                    {
                        ["fov"] = cameraFov,
                        ["controls"] = cameraControls,
                        ["primaryAction"] = primaryAction,
                        ["primaryActionHoldWindup"] = primaryActionHoldWindup,
                        ["holdingWindup"] = holdingWindup,
                        ["actionCharge"] = actionCharge,
                        ["mouseSensitivity"] = ContinuousAreaConfig.ResolveMouseSensitivity(state.Campaign),
                        ["invertY"] = ContinuousAreaConfig.ResolveInvertY(state.Campaign),
                        ["activeSlot"] = activeHotbarSlot,
                        ["hotbarItems"] = ProjectFpsHotbarItems(runner, state, imageUrl),
                        ["preset"] = worldCam.Preset,
                        ["projection"] = worldCam.Projection,
                        ["yaw"] = Math.Round(worldCam.Yaw, 4),
                        ["pitch"] = Math.Round(worldCam.Pitch, 4),
                        ["orthoSize"] = worldCam.OrthoSize is double os ? Math.Round(os, 4) : null,
                        ["zoom"] = Math.Round(worldCam.Zoom, 4),
                        ["distance"] = Math.Round(worldCam.Distance, 4),
                        ["clampBounds"] = worldCam.ClampBounds,
                        ["inputMapping"] = worldCam.InputMapping,
                        ["pan"] = new JsonArray(Math.Round(worldCam.PanX, 4), Math.Round(worldCam.PanZ, 4)),
                        ["selectedCell"] = worldCam.SelectedCell is { } sc ? new JsonArray(sc.X, sc.Y) : null,
                    };
                    return (cam, Viewmodel(runner, state, imageUrl));
                },
                cloneCamera: clone || enrichCamera is not null,
                cloneViewmodel: clone);

            enrichCamera?.Invoke(cameraJson);
            Set("camera", cameraJson);
            Set("viewmodel", viewmodelJson);
            Set("combatFeedback", new JsonObject
            {
                ["hitSeq"] = session.RealtimeHitSeq,
                ["hitStopMs"] = session.RealtimeHitStopMs,
                ["hitMarker"] = session.RealtimeHitMarker,
            });
            TacticsArea? squadTacticsSetup = TacticsArea.Find(runner.Rules, state.Area.QualifiedId);
            Set("squad", new JsonObject
            {
                ["activeLeader"] = TacticsDomain.ActiveLeaderIndex(state),
                ["stance"] = tacticsStateForCache?.SquadStance ?? "follow",
                ["focusTarget"] = tacticsStateForCache?.SquadFocusTarget,
                ["companionsEnabled"] = squadTacticsSetup?.Companions?.Enabled == true,
            });

            string formattedDate = runner.CurrentDate.Formatted;
            SessionProjectionCache.WorldUiBundle worldUi = cache.GetOrBuildWorldUi(
                gameplayEpoch,
                session.VerboseJournal,
                formattedDate,
                imageUrls,
                () =>
                {
                    AreaLighting? worldLighting = null;
                    AreaMapVisibility? worldVis = null;
                    AreaLighting WorldLighting() => worldLighting ??= GetLighting();
                    AreaMapVisibility WorldVis() => worldVis ??= GetMapVisibility();
                    var rawFloorItems = runner.Puzzles.FloorItemsInArea(state.Area);
                    JsonArray floorItems = rawFloorItems.Count == 0 || isDark
                        ? []
                        : new(rawFloorItems
                            .Where(stack => runner.Lighting.IsCellVisible(stack.X, stack.Y, WorldLighting())
                                && WorldVis().IsVisible(stack.X, stack.Y))
                            .Select(stack => (JsonNode)new JsonObject
                            {
                                ["x"] = stack.X,
                                ["y"] = stack.Y,
                                ["itemId"] = stack.Copy.Item.Id,
                                ["name"] = stack.Copy.DisplayName,
                                ["count"] = stack.Count,
                                ["atParty"] = stack.X == state.X && stack.Y == state.Y,
                            }).ToArray());
                    var rawPits = runner.Puzzles.ActivePitsInArea(state.Area);
                    JsonArray pits = rawPits.Count == 0 || isDark
                        ? []
                        : new(rawPits
                            .Where(pit => WorldVis().IsExplored(pit.X, pit.Y))
                            .Select(pit => (JsonNode)new JsonObject
                            {
                                ["x"] = pit.X,
                                ["y"] = pit.Y,
                                ["toArea"] = pit.TargetArea.Name,
                            }).ToArray());
                    var rawPlates = runner.Puzzles.ActiveWeightedPlates(state.Area);
                    JsonArray plates = rawPlates.Count == 0 || isDark
                        ? []
                        : new(rawPlates
                            .Where(plate => WorldVis().IsExplored(plate.X, plate.Y))
                            .Select(plate => (JsonNode)new JsonObject
                            {
                                ["x"] = plate.X,
                                ["y"] = plate.Y,
                                ["pressed"] = plate.Pressed,
                            }).ToArray());
                    MenuFact? currentMenu = runner.Choices.CurrentMenu();
                    JsonArray menu = new((currentMenu?.Options ?? []).Select(option => (JsonNode)new JsonObject
                    {
                        ["number"] = option.Number,
                        ["label"] = option.Label,
                    }).ToArray());
                    string? menuText = currentMenu is { Options.Count: > 0 } && !string.IsNullOrWhiteSpace(currentMenu.Text)
                        ? currentMenu.Text
                        : null;
                    JsonObject? ask = runner.Asking.AskPrompt() is AskFact askFact ? new JsonObject
                    {
                        ["text"] = askFact.Text,
                        ["speaker"] = askFact.Speaker,
                        ["topics"] = Strings(askFact.Topics),
                    } : null;
                    JsonObject? prompt = runner.Choices.CurrentPrompt() is PromptFact promptFact ? new JsonObject
                    {
                        ["text"] = promptFact.Text,
                        ["allowCancel"] = promptFact.AllowCancel,
                        ["mode"] = promptFact.InputMode,
                        ["min"] = promptFact.Min,
                        ["max"] = promptFact.Max,
                        ["maxLength"] = promptFact.MaxLength,
                        ["defaultValue"] = promptFact.DefaultValue,
                    } : null;
                    JsonArray interactions = new(runner.Interactions.AvailableInteractions().Select(i => (JsonNode)new JsonObject
                    {
                        ["label"] = i.Label,
                        ["direction"] = i.Direction is Facing d ? Facings.Name(d) : null,
                        ["command"] = i.Command,
                    }).ToArray());
                    var rawObjects = runner.AreaObjects.VisibleObjects();
                    JsonArray objects = rawObjects.Count == 0 || isDark
                        ? []
                        : new(rawObjects
                            .Where(obj => runner.Lighting.IsCellVisible(obj.X, obj.Y, WorldLighting())
                                && WorldVis().IsVisible(obj.X, obj.Y))
                            .Select(obj =>
                        {
                            int distance = Math.Abs(obj.X - state.X) + Math.Abs(obj.Y - state.Y);
                            string? bearing = distance > 0 ? Facings.Name(runner.Grid.PrimaryDirectionTo(obj.X, obj.Y)) : null;
                            JsonArray objConditions = [];
                            string objKey = StimulusEngine.ObjectKey(state.Area.QualifiedId, obj.Id);
                            if (state.Features.ObjectStates.TryGetValue(objKey, out WorldObjectState? os) && os.ActiveConditions.Count > 0)
                            {
                                foreach (RustyTales.Core.Conditions.ActiveCondition ac in os.ActiveConditions.Entries)
                                {
                                    objConditions.Add((JsonNode)new JsonObject
                                    {
                                        ["id"] = ac.Condition.QualifiedId,
                                        ["name"] = ac.Condition.Name,
                                        ["slot"] = ac.Slot,
                                    });
                                }
                            }

                            BoardObject? boardMeta = runner.Board.Find(state.Area, obj.Id);
                            JsonObject objNode = new()
                            {
                                ["id"] = obj.Id,
                                ["name"] = obj.Name,
                                ["kind"] = boardMeta?.Kind ?? obj.Id,
                                ["source"] = "object",
                                ["x"] = obj.X,
                                ["y"] = obj.Y,
                                ["width"] = boardMeta?.Width ?? 1,
                                ["height"] = boardMeta?.Height ?? 1,
                                ["dynamic"] = boardMeta?.Dynamic ?? false,
                                ["attached"] = boardMeta?.Attached ?? false,
                                ["distance"] = distance,
                                ["adjacent"] = obj.InReach,
                                ["direction"] = obj.Direction is Facing d ? Facings.Name(d) : null,
                                ["bearing"] = bearing,
                                ["verbs"] = new JsonArray(obj.Verbs.Select(v => (JsonNode)new JsonObject
                                {
                                    ["verb"] = v.Verb,
                                    ["label"] = v.Label,
                                    ["command"] = v.Command,
                                    ["available"] = v.Available,
                                    ["hint"] = v.Hint,
                                }).ToArray()),
                            };
                            if (objConditions.Count > 0)
                            {
                                objNode["conditions"] = objConditions;
                            }

                            if (BuildObjectStateJson(os) is JsonObject stateObj)
                            {
                                objNode["state"] = stateObj;
                            }

                            return (JsonNode)objNode;
                        }).ToArray());
                    IReadOnlyList<RecipeSummary> recipesList = runner.Crafting.Recipes();
                    JsonArray? recipes = recipesList.Count > 0
                        ? new JsonArray(recipesList.Select(recipe => (JsonNode)new JsonObject
                        {
                            ["id"] = recipe.Id,
                            ["qualifiedId"] = recipe.QualifiedId,
                            ["name"] = recipe.Name,
                            ["description"] = recipe.Description,
                            ["available"] = recipe.Available,
                            ["canCraft"] = recipe.CanCraft,
                            ["canCraftByMember"] = new JsonArray(recipe.CanCraftByMember.Select(can => (JsonNode)can).ToArray()),
                            ["hasCheck"] = recipe.HasCheck,
                            ["inputs"] = Strings(recipe.Inputs),
                            ["outputs"] = Strings(recipe.Outputs),
                        }).ToArray())
                        : null;
                    JsonArray hud = new(runner.EvaluateHud().Select(entry => (JsonNode)new JsonObject
                    {
                        ["id"] = entry.Id,
                        ["label"] = entry.Label,
                        ["value"] = entry.Value,
                        ["slot"] = entry.Slot,
                    }).ToArray());
                    JsonArray campaignActions = new(runner.AvailableCampaignActions().Select(action => (JsonNode)new JsonObject
                    {
                        ["id"] = action.Id,
                        ["label"] = action.Label,
                    }).ToArray());
                    JsonArray codex = new(runner.EvaluateCodex().Select(entry => (JsonNode)BuildCodexEntry(entry)).ToArray());
                    JsonObject journal = BuildJournal(runner);
                    JsonObject? picture = state.Picture is Definition shown ? Picture(playRules, shown, imageUrl) : null;
                    ResolvedView2D? activeView2D = AreaView2D.ResolveForParty(runner);
                    JsonObject? view2d = activeView2D is not null
                        ? new JsonObject
                        {
                            ["asset"] = activeView2D.Asset.QualifiedId,
                            ["frameIndex"] = activeView2D.FrameIndex,
                            ["overridden"] = state.Picture is not null,
                            ["picture"] = Picture(playRules, activeView2D.Asset, imageUrl),
                        }
                        : null;
                    JsonObject? vignette = null;
                    JsonArray viewOptions = new(runner.CurrentViews().Select(view => (JsonNode)Presentation(playRules, view, imageUrl)).ToArray());
                    JsonObject? view = state.ViewedCharacter is Character viewed
                        ? runner.ViewFor(viewed) is ViewPresentation selected
                            ? new JsonObject
                            {
                                ["member"] = state.Party.IndexOf(viewed) + 1,
                                ["who"] = viewed.Name,
                                ["mode"] = selected.Mode,
                                ["text"] = selected.Text,
                                ["picture"] = selected.Picture is Definition selectedPicture ? Picture(playRules, selectedPicture, imageUrl) : null,
                            }
                            : null
                        : null;
                    return new SessionProjectionCache.WorldUiBundle(
                        floorItems, pits, plates, menu, menuText, ask, prompt, interactions, objects, recipes, hud, campaignActions, codex, journal, picture, view2d, vignette, viewOptions, view);
                },
                clone);

            Set("floorItems", worldUi.FloorItems);
            Set("pits", worldUi.Pits);
            Set("plates", worldUi.Plates);
            Set("menu", worldUi.Menu);
            Set("menuText", worldUi.MenuText);
            Set("ask", worldUi.Ask);
            Set("prompt", worldUi.Prompt);
            Set("lighting", lightingJson);

            (JsonArray actorsJson, JsonObject? continuousMapJson) = cache.GetOrBuildActorsAndContinuousMap(
                gameplayEpoch,
                state.Area,
                contPoseHash,
                tacticsVisualVersion,
                isDark,
                imageUrls,
                () =>
                {
                    IReadOnlyList<ActiveActor> areaActors = runner.Actors.InArea();
                    bool hasNonBodyActors = areaActors.Any(actor => !actor.HasBody);
                    bool needGridVis = hasNonBodyActors || !isContinuous;
                    AreaLighting? actLighting = needGridVis ? GetLighting() : null;
                    AreaMapVisibility? actVis = needGridVis ? GetMapVisibility() : null;

                    Dictionary<string, Facing> adjacentDirections = needGridVis
                        ? runner.Actors.Adjacent()
                            .Where(entry => !isDark
                                && runner.Lighting.IsCellVisible(entry.Actor.X, entry.Actor.Y, actLighting!)
                                && actVis!.IsVisible(entry.Actor.X, entry.Actor.Y))
                            .ToDictionary(entry => entry.Actor.Id, entry => entry.Direction, StringComparer.Ordinal)
                        : [];

                    List<JsonNode> mapActors = hasNonBodyActors
                        ? areaActors
                            .Where(actor => !actor.HasBody && !isDark
                                && runner.Lighting.IsCellVisible(actor.X, actor.Y, actLighting!)
                                && actVis!.IsVisible(actor.X, actor.Y))
                            .Select(actor =>
                            {
                                bool adjacent = adjacentDirections.TryGetValue(actor.Id, out Facing dir);
                                int distance = Math.Abs(actor.X - state.X) + Math.Abs(actor.Y - state.Y);
                                string? bearing = distance > 0 ? Facings.Name(runner.Grid.PrimaryDirectionTo(actor.X, actor.Y)) : null;
                                string disposition = actor.IsHostile ? "hostile" : actor.Event is not null ? "friendly" : "neutral";
                                return (JsonNode)new JsonObject
                                {
                                    ["id"] = actor.Id,
                                    ["name"] = actor.Name,
                                    ["x"] = actor.X,
                                    ["y"] = actor.Y,
                                    ["distance"] = distance,
                                    ["adjacent"] = adjacent,
                                    ["direction"] = adjacent ? Facings.Name(dir) : null,
                                    ["bearing"] = bearing,
                                    ["talkable"] = actor.Event is not null,
                                    ["passable"] = actor.Passable,
                                    ["disposition"] = disposition,
                                    ["tags"] = Strings(actor.Tags ?? []),
                                    ["iconPicture"] = actor.Sprite is Definition drawn ? Picture(playRules, drawn, imageUrl) : null,
                                };
                            }).ToList()
                        : [];

                    if (squadTacticsSetup is TacticsArea tacticsSetup
                        && tacticsStateForCache is TacticsState tacticsState
                        && tacticsState.Areas.TryGetValue(state.Area.QualifiedId, out SortedDictionary<string, TacticalBody>? tacticalBodies))
                    {
                        bool hasRadar = state.Party.Any(member =>
                            member.Conditions.Any(condition => playRules.HasTag(condition, "radar"))
                            || member.Equipment.Any(item => playRules.HasTag(item, "radar")));
                        Dictionary<string, ActiveActor> people = areaActors.Where(actor => actor.HasBody).ToDictionary(actor => actor.Id, StringComparer.Ordinal);
                        foreach (TacticalBody body in tacticalBodies.Values)
                        {
                            BodyPlacement? placement = tacticsSetup.ResolvePlacement(body.Id, tacticsState, state);
                            if (placement is null || placement.Party)
                            {
                                continue;
                            }

                            bool normallyVisible;
                            bool radarVisible;
                            int distance;
                            string? bearing;
                            bool isAdjacent = false;
                            if (activeContPose is not null && body.HasWorldPose)
                            {
                                double dx = body.WorldX!.Value - activeContPose.X;
                                double dy = body.WorldY!.Value - activeContPose.Y;
                                double dz = body.WorldZ!.Value - activeContPose.Z;
                                double dist3d = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
                                normallyVisible = !isDark && dist3d <= 40.0;
                                radarVisible = hasRadar && dist3d <= 80.0;
                                distance = (int)Math.Round(dist3d);
                                isAdjacent = dist3d <= (placement.InteractReach ?? 3.5);
                                if (dist3d > 0.05)
                                {
                                    double yawDeg = ContinuousAreaConfig.NormalizeYaw(Math.Atan2(dx, -dy) * (180.0 / Math.PI));
                                    bearing = Facings.Name(ContinuousAreaConfig.NearestFacing(yawDeg));
                                }
                                else
                                {
                                    bearing = null;
                                }
                            }
                            else
                            {
                                actLighting ??= GetLighting();
                                actVis ??= GetMapVisibility();
                                normallyVisible = !isDark
                                    && runner.Lighting.IsCellVisible(body.X, body.Y, actLighting)
                                    && actVis.IsVisible(body.X, body.Y);
                                radarVisible = hasRadar && (actVis.IsVisible(body.X, body.Y) || actVis.IsExplored(body.X, body.Y));
                                distance = Math.Abs(body.X - state.X) + Math.Abs(body.Y - state.Y);
                                bearing = distance > 0 ? Facings.Name(runner.Grid.PrimaryDirectionTo(body.X, body.Y)) : null;
                            }

                            if (!normallyVisible && !radarVisible)
                            {
                                continue;
                            }

                            string disposition = Attitudes.Name(tacticsSetup.TowardParty(body, placement, state));
                            ActiveActor? person = body.IsPerson ? people.GetValueOrDefault(body.Id) : null;
                            Facing? beside = person is not null && adjacentDirections.TryGetValue(body.Id, out Facing toward) ? toward : null;
                            Definition? iconAsset = person?.Sprite;
                            if (iconAsset is null && placement.Body is Definition bodyDef)
                            {
                                if (!playRules.Icons.TryGetValue(bodyDef, out iconAsset))
                                {
                                    playRules.Figures.TryGetValue(bodyDef, out iconAsset);
                                }
                            }

                            if (iconAsset is null && placement.Members.Count > 0 && placement.Members[0].Template is Definition ownDefense)
                            {
                                if (!playRules.Icons.TryGetValue(ownDefense, out iconAsset))
                                {
                                    playRules.Figures.TryGetValue(ownDefense, out iconAsset);
                                }
                            }

                            int standingCount = placement.Members.Count > 0
                                ? body.Members.Values.Count(id => state.Characters.AllCharacters.Find(id) is Character member && !DefeatedRule.Holds(runner.Rules, member))
                                : 1;
                            string displayName = placement.Members.Count > 1
                                ? $"{placement.Name} ({standingCount})"
                                : placement.Name;
                            JsonObject actorJson = new()
                            {
                                ["id"] = body.Id,
                                ["name"] = displayName,
                                ["x"] = body.X,
                                ["y"] = body.Y,
                                ["distance"] = distance,
                                ["adjacent"] = isAdjacent || beside is not null,
                                ["direction"] = beside is Facing way ? Facings.Name(way) : isAdjacent ? bearing : null,
                                ["bearing"] = bearing,
                                ["talkable"] = placement.InteractEvent is not null || (person?.Event is not null && disposition != "hostile"),
                                ["hostile"] = disposition == "hostile",
                                ["tactical"] = true,
                                ["radar"] = !normallyVisible && radarVisible,
                                ["faction"] = placement.Faction,
                                ["disposition"] = disposition,
                                ["iconPicture"] = iconAsset is not null ? Picture(playRules, iconAsset, imageUrl) : null,
                            };
                            if (body.HasWorldPose)
                            {
                                actorJson["worldX"] = Math.Round(body.WorldX!.Value, 2);
                                actorJson["worldY"] = Math.Round(body.WorldY!.Value, 2);
                            }

                            mapActors.Add(actorJson);
                        }
                    }

                    JsonObject? contMap = BuildContinuousMap(runner, playRules, state, mapActors);
                    return (new JsonArray(mapActors.ToArray()), contMap);
                },
                clone);

            Set("actors", actorsJson);
            Set("continuousMap", continuousMapJson);
            Set("sky", skyJson);
            Set("interactions", worldUi.Interactions);
            JsonArray objectsJson = activeContPose is not null
                ? cache.GetOrBuildContinuousObjects(
                    gameplayEpoch,
                    state.Area,
                    contPoseHash,
                    isDark,
                    () => BuildContinuousObjects(runner, playRules, state, activeContPose, isDark, GetLighting, GetMapVisibility),
                    clone)
                : worldUi.Objects;
            Set("objects", objectsJson);
            Set("recipes", worldUi.Recipes);
            Set("hud", worldUi.Hud);
            Set("campaignActions", worldUi.CampaignActions);
            Set("codex", worldUi.Codex);
            JsonObject journalJson = worldUi.Journal;
            if (journalJson["location"] is JsonObject journalLoc
                && (!journalLoc.TryGetPropertyValue("elapsedDays", out JsonNode? prevDays)
                    || prevDays is not JsonValue pv
                    || !pv.TryGetValue(out decimal prevDec)
                    || prevDec != state.ElapsedDays))
            {
                journalLoc["elapsedDays"] = state.ElapsedDays;
            }

            Set("journal", journalJson);
            Set("commands", cache.GetOrBuildCommands(playRules, () => CampaignRunner.CommandListFor(playRules.Domains, playRules.Scripts)));
            Set("elapsedDays", state.ElapsedDays);
            Set("elapsedSteps", state.ElapsedSteps);

            // Domain projection slices: separate static/gameplay slices from real-time motion slices so a body-motion clock step reuses unchanged slices (#12128).
            CampaignContext? lazyDomainContext = null;
            CampaignContext GetDomainContext() => lazyDomainContext ??= new CampaignContext(runner, null, []);

            (Dictionary<string, JsonNode?> staticSlices, JsonObject? panelIcons, bool panelsHaveDynamicIcon) = cache.GetOrBuildStaticDomainSlices(
                gameplayEpoch,
                imageUrls,
                () =>
                {
                    CampaignContext ctx = GetDomainContext();
                    JsonObject tempSlices = [];
                    foreach (ProjectionSlice slice in playRules.Domains.Slices)
                    {
                        if (slice.Key is "tactics" or "world_interaction" or "continuous" or "calendar" or "automap" or "views")
                        {
                            continue;
                        }

                        if (slice.Key == "panels")
                        {
                            tempSlices["panels"] = cache.GetOrBuildPanelsSlice(playRules, imageUrls, () => slice.Project(ctx));
                        }
                        else
                        {
                            tempSlices[slice.Key] = slice.Project(ctx);
                        }
                    }

                    JsonObject? icons = EnrichPanelIcons(playRules, tempSlices, imageUrl, out bool hasDynamicIcon);
                    EnrichFormationProjection(runner, playRules, state, tempSlices, imageUrl);
                    Dictionary<string, JsonNode?> map = new(tempSlices.Count, StringComparer.Ordinal);
                    foreach (KeyValuePair<string, JsonNode?> kv in tempSlices.ToList())
                    {
                        tempSlices.Remove(kv.Key);
                        map[kv.Key] = kv.Value;
                    }

                    return (map, icons, hasDynamicIcon);
                },
                clone);

            List<(string Key, JsonNode? Value)> slicesList = new(playRules.Domains.Slices.Count);
            JsonNode? liveViewsNode = null;
            int automapCellX = activeContPose is not null ? (int)Math.Floor(activeContPose.X) : state.X;
            int automapCellY = activeContPose is not null ? (int)Math.Floor(activeContPose.Y) : state.Y;
            foreach (ProjectionSlice slice in playRules.Domains.Slices)
            {
                JsonNode? sliceVal = slice.Key switch
                {
                    "tactics" => cache.GetOrBuildTacticsSlice(gameplayEpoch, state.Area, tacticsVisualVersion, activeTacticalTimerMs, () => slice.Project(GetDomainContext()), clone),
                    "world_interaction" => cache.GetOrBuildWorldInteractionSlice(gameplayEpoch, state.Area, contPoseHash, tacticsVisualVersion, () => slice.Project(GetDomainContext()), clone),
                    "continuous" => cache.GetOrBuildContinuousSlice(state.Area, contPoseHash, () => slice.Project(GetDomainContext()), clone),
                    "automap" => cache.GetOrBuildAutomapSlice(mapEpoch, state.Area, automapCellX, automapCellY, () => slice.Project(GetDomainContext()), clone),
                    "calendar" => slice.Project(GetDomainContext()),
                    "views" => slice.Project(GetDomainContext()),
                    _ => staticSlices.TryGetValue(slice.Key, out JsonNode? cachedSlice) ? cachedSlice : null,
                };
                if (slice.Key == "views")
                {
                    liveViewsNode = sliceVal;
                }

                slicesList.Add((slice.Key, sliceVal));
            }

            if (panelsHaveDynamicIcon && liveViewsNode is not null)
            {
                panelIcons = clone ? (panelIcons ?? []) : (panelIcons?.DeepClone().AsObject() ?? []);
                CollectScriptIconPictures(playRules, liveViewsNode, panelIcons, imageUrl);
                if (panelIcons.Count == 0)
                {
                    panelIcons = null;
                }
            }

            sliceFields = slicesList;
            Set("panelIcons", panelIcons);
            Set("slices", null);
            // Whether something waits for an answer before the party can explore on (a fight has its own screen), and the place it is at
            // (a shop, a travel service), if one is open.
            Set("busy", session.Screen == Screen.Play && runner.IsAwaitingInput());
            Set("openPlace", runner.Rules.Domains.OpenGate(state.Domains)?.Gate.Kind);
            Set("party", cache.GetOrBuildParty(
                playRules,
                runner,
                partySig,
                imageUrls,
                () => new JsonArray(state.Party.Select((character, index) =>
                {
                    JsonObject m = Member(playRules, character, imageUrl, runner);
                    if (runner.FormationRow(character) is int row)
                    {
                        m["row"] = row == 0 ? "front" : "back";
                        m["rank"] = row;
                    }

                    return (JsonNode)m;
                }).ToArray()),
                clone));
            (JsonArray inventoryJson, JsonObject packsJson) = cache.GetOrBuildInventoryAndPacks(
                playRules,
                inventorySig,
                session.InventoryMember,
                runner.Packs.Shared,
                imageUrls,
                () =>
                {
                    JsonArray inv = new(state.Inventory.Copies
                        .GroupBy(copy => (copy.Item.QualifiedId, copy.DisplayName, copy.Identified))
                        .Select(copies => (JsonNode)new JsonObject
                        {
                            ["id"] = copies.Key.QualifiedId,
                            ["name"] = copies.Key.DisplayName,
                            ["count"] = copies.Count(),
                            ["identified"] = copies.Key.Identified,
                            ["usable"] = copies.Key.Identified && copies.First().Item.Json.TryGetProperty("use", out _),
                            ["useTarget"] = copies.Key.Identified && copies.First().Item.Json.TryGetProperty("use", out JsonElement invUseEl)
                                ? (invUseEl.TryGetProperty("target", out JsonElement invTargetEl) ? invTargetEl.GetString() : "ally")
                                : null,
                        }).ToArray());
                    Pack activePack = state.Inventory;
                    if (!runner.Packs.Shared && state.Party.Count > 0)
                    {
                        int idx = session.InventoryMember is int openMember && openMember >= 0 && openMember < state.Party.Count
                            ? openMember
                            : state.SelectedMember is int sel && sel >= 1 && sel <= state.Party.Count
                                ? sel - 1
                                : 0;
                        activePack = state.Party[idx].Pack;
                    }

                    JsonObject pks = new()
                    {
                        ["shared"] = runner.Packs.Shared,
                        ["spaces"] = runner.Packs.Spaces,
                        ["columns"] = runner.Packs.Columns,
                        ["showCoords"] = runner.Packs.ShowCoords,
                        ["fillPanel"] = runner.Packs.FillPanel,
                        ["occupied"] = activePack.OccupiedCellCount(),
                        ["cells"] = Cells(playRules, activePack, imageUrl),
                        ["open"] = session.InventoryMember,
                    };
                    return (inv, pks);
                },
                clone);
            Set("inventory", inventoryJson);
            Set("packs", packsJson);
            Set("ended", state.Ended);
            Set("endedText", state.EndedText);
            if (state.Ended)
            {
                Set("saves", CampaignSaves(session, state.Campaign));
            }

            Set("log", Strings(session.Log));
            Set("picture", worldUi.Picture);
            Set("view2d", worldUi.View2d);
            Definition? shownVisual = state.Picture
                ?? RustyTales.Game.Presentation.SceneView.Backdrop(playRules, state)
                ?? (!WorldCameraDomain.ResolveFor(runner).IsOrthographic
                    ? AreaView2D.ResolveForParty(runner)?.Asset
                    : null);
            Set("vignette", shownVisual is Definition { Type.Name: "vignette" } activeVignette
                ? VignetteMetadata(session, playRules, activeVignette)
                : null);
            Set("music", state.Music?.QualifiedId);
            Set("viewEvent", state.ViewEvent?.QualifiedId);
            Set("viewOptions", worldUi.ViewOptions);
            Set("view", worldUi.View);
        }
    }

    private static readonly Func<ModuleSet, Definition, string?> NoAssetUrl = (_, _) => null;

    /// <summary>Copies a JSON value into the Engine's node, edge and UTF-8 arrays.</summary>
    public static UiValue ToUiValue(JsonNode root)
    {
        UiValueBuilder builder = new(256, 256, 4096);
        return builder.BuildNode(root);
    }

    /// <summary>Allocation-minimal encoder from <see cref="JsonNode"/> trees or flat field lists into Engine <see cref="UiValue"/>.</summary>
    private sealed class UiValueBuilder
    {
        private readonly List<StructuredValueNode> _nodes;
        private readonly List<uint> _edges;
        private readonly List<uint> _scratch = new(64);
        private byte[] _text;
        private int _textLength;

        public UiValueBuilder(int nodeCapacity, int edgeCapacity, int textCapacity)
        {
            _nodes = new List<StructuredValueNode>(nodeCapacity);
            _edges = new List<uint>(edgeCapacity);
            _text = new byte[textCapacity];
        }

        public int NodeCount => _nodes.Count;
        public int EdgeCount => _edges.Count;
        public int TextLength => _textLength;

        public UiValue BuildNode(JsonNode root)
        {
            uint index = Add(root, null);
            return Finish(index);
        }

        public UiValue BuildRoot(
            List<(string Key, JsonNode? Value)> fields,
            List<(string Key, JsonNode? Value)>? sliceFields)
        {
            int start = _scratch.Count;
            for (int i = 0; i < fields.Count; i++)
            {
                (string key, JsonNode? value) = fields[i];
                uint child = key == "slices" && sliceFields is not null
                    ? AddFlatObject(sliceFields, key)
                    : Add(value, key);
                _scratch.Add(child);
            }

            uint edgeStart = (uint)_edges.Count;
            int count = _scratch.Count - start;
            for (int i = start; i < _scratch.Count; i++)
            {
                _edges.Add(_scratch[i]);
            }

            _scratch.RemoveRange(start, count);
            _nodes.Add(new(StructuredValueKind.Object, 0, 0, 0, 0, 0, 0, edgeStart, (uint)count));
            return Finish((uint)_nodes.Count - 1);
        }

        private UiValue Finish(uint rootIndex)
        {
            byte[] text = new byte[_textLength];
            Buffer.BlockCopy(_text, 0, text, 0, _textLength);
            return new UiValue(_nodes.ToArray(), _edges.ToArray(), rootIndex, text);
        }

        private uint AddFlatObject(List<(string Key, JsonNode? Value)> fields, string? key)
        {
            (uint keyOffset, uint keyLength) = key is null ? (0u, 0u) : AddText(key);
            int start = _scratch.Count;
            for (int i = 0; i < fields.Count; i++)
            {
                (string fieldKey, JsonNode? fieldValue) = fields[i];
                uint child = Add(fieldValue, fieldKey);
                _scratch.Add(child);
            }

            uint edgeStart = (uint)_edges.Count;
            int count = _scratch.Count - start;
            for (int i = start; i < _scratch.Count; i++)
            {
                _edges.Add(_scratch[i]);
            }

            _scratch.RemoveRange(start, count);
            _nodes.Add(new(StructuredValueKind.Object, 0, 0, keyOffset, keyLength, 0, 0, edgeStart, (uint)count));
            return (uint)_nodes.Count - 1;
        }

        private uint Add(JsonNode? node, string? key)
        {
            (uint keyOffset, uint keyLength) = key is null ? (0u, 0u) : AddText(key);
            StructuredValueNode value;
            switch (node)
            {
                case null:
                    value = new(StructuredValueKind.Null, 0, 0, keyOffset, keyLength, 0, 0, 0, 0);
                    break;
                case JsonObject members:
                {
                    int start = _scratch.Count;
                    foreach (KeyValuePair<string, JsonNode?> member in members)
                    {
                        uint child = Add(member.Value, member.Key);
                        _scratch.Add(child);
                    }

                    uint edgeStart = (uint)_edges.Count;
                    int count = _scratch.Count - start;
                    for (int i = start; i < _scratch.Count; i++)
                    {
                        _edges.Add(_scratch[i]);
                    }

                    _scratch.RemoveRange(start, count);
                    value = new(StructuredValueKind.Object, 0, 0, keyOffset, keyLength, 0, 0, edgeStart, (uint)count);
                    break;
                }
                case JsonArray elements:
                {
                    int start = _scratch.Count;
                    for (int i = 0; i < elements.Count; i++)
                    {
                        uint child = Add(elements[i], null);
                        _scratch.Add(child);
                    }

                    uint edgeStart = (uint)_edges.Count;
                    int count = _scratch.Count - start;
                    for (int i = start; i < _scratch.Count; i++)
                    {
                        _edges.Add(_scratch[i]);
                    }

                    _scratch.RemoveRange(start, count);
                    value = new(StructuredValueKind.Array, 0, 0, keyOffset, keyLength, 0, 0, edgeStart, (uint)count);
                    break;
                }
                default:
                    value = node.GetValueKind() switch
                    {
                        JsonValueKind.String => StringNode(node.GetValue<string>(), keyOffset, keyLength),
                        JsonValueKind.Number => new(StructuredValueKind.Number, 0, ReadDouble(node), keyOffset, keyLength, 0, 0, 0, 0),
                        JsonValueKind.True => new(StructuredValueKind.Bool, 1, 0, keyOffset, keyLength, 0, 0, 0, 0),
                        JsonValueKind.False => new(StructuredValueKind.Bool, 0, 0, keyOffset, keyLength, 0, 0, 0, 0),
                        _ => new(StructuredValueKind.Null, 0, 0, keyOffset, keyLength, 0, 0, 0, 0),
                    };
                    break;
            }

            _nodes.Add(value);
            return (uint)_nodes.Count - 1;
        }

        private StructuredValueNode StringNode(string value, uint keyOffset, uint keyLength)
        {
            (uint offset, uint length) = AddText(value);
            return new(StructuredValueKind.String, 0, 0, keyOffset, keyLength, offset, length, 0, 0);
        }

        private (uint Offset, uint Length) AddText(string value)
        {
            if (value.Length == 0)
            {
                return ((uint)_textLength, 0u);
            }

            int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
            if (_textLength + maxBytes > _text.Length)
            {
                int next = Math.Max(_text.Length * 2, _textLength + maxBytes);
                Array.Resize(ref _text, next);
            }

            int written = Encoding.UTF8.GetBytes(value.AsSpan(), _text.AsSpan(_textLength));
            uint offset = (uint)_textLength;
            _textLength += written;
            return (offset, (uint)written);
        }

        private static double ReadDouble(JsonNode node)
        {
            if (node is JsonValue v)
            {
                if (v.TryGetValue(out double d)) return d;
                if (v.TryGetValue(out int i)) return i;
                if (v.TryGetValue(out long l)) return l;
                if (v.TryGetValue(out decimal m)) return (double)m;
                if (v.TryGetValue(out float f)) return f;
                if (v.TryGetValue(out uint ui)) return ui;
                if (v.TryGetValue(out ulong ul)) return ul;
                if (v.TryGetValue(out short s)) return s;
                if (v.TryGetValue(out byte b)) return b;
                if (v.TryGetValue(out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double parsed)) return parsed;
            }

            return double.Parse(node.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>This campaign's recent saves, newest first, for the title screen and the end of the game.</summary>
    private static JsonArray CampaignSaves(GameSession session, Definition campaign) =>
        new(session.SaveIndex
            .Where(save => string.Equals(save.CampaignId, campaign.Module, StringComparison.OrdinalIgnoreCase))
            .Select(save => (JsonNode)new JsonObject
            {
                ["slot"] = save.Slot,
                ["campaignId"] = save.CampaignId,
                ["campaignName"] = save.CampaignName,
                ["areaName"] = save.AreaName,
                ["savedAt"] = save.SavedAtUtc,
            })
            .ToArray());

    private static JsonObject BuildTitleScreen(GameSession session, RuleSet rules, Definition campaign, Func<Definition, string?> imageUrl)
    {
        CampaignTitleScreenConfig config = CampaignTitleScreen.Read(rules, campaign)!;
        return new JsonObject
        {
            ["title"] = config.Title,
            ["subtitle"] = config.Subtitle,
            ["tagline"] = config.Tagline,
            ["credits"] = config.Credits,
            ["layout"] = config.Layout,
            ["hasStartingParty"] = config.HasStartingParty,
            ["backdrop"] = config.BackdropAsset is not null ? Picture(rules, config.BackdropAsset, imageUrl) : null,
            ["logo"] = config.LogoAsset is not null ? Picture(rules, config.LogoAsset, imageUrl) : null,
            ["labels"] = new JsonObject(config.Labels.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)JsonValue.Create(pair.Value)))),
            ["hide"] = new JsonArray(config.Hide.Select(item => (JsonNode)item).ToArray()),
            ["saves"] = CampaignSaves(session, campaign),
            ["quickStarts"] = new JsonArray(config.QuickStarts.Select(qs => (JsonNode)new JsonObject
            {
                ["id"] = qs.Id,
                ["label"] = qs.Label,
                ["description"] = qs.Description,
                ["primary"] = qs.Primary,
                ["options"] = new JsonObject(qs.Options.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)CampaignTitleScreen.ValueToJsonNode(pair.Value)))),
            }).ToArray()),
            ["newGame"] = new JsonObject
            {
                ["title"] = config.NewGame.Title,
                ["allowSeed"] = config.NewGame.AllowSeed,
                ["options"] = new JsonArray(config.NewGame.Options.Select(opt => (JsonNode)new JsonObject
                {
                    ["id"] = opt.Id,
                    ["label"] = opt.Label,
                    ["description"] = opt.Description,
                    ["kind"] = opt.Kind,
                    ["default"] = CampaignTitleScreen.ValueToJsonNode(opt.Default),
                    ["min"] = opt.Min,
                    ["max"] = opt.Max,
                    ["step"] = opt.Step,
                    ["choices"] = new JsonArray(opt.Choices.Select(c => (JsonNode)new JsonObject
                    {
                        ["value"] = c.Value,
                        ["label"] = c.Label,
                    }).ToArray()),
                }).ToArray()),
            },
        };
    }

    private static string Status(GameSession session)
    {
        return session.Screen switch
        {
            Screen.Title => $"{session.Campaigns.Count} campaign(s) available",
            Screen.CampaignTitle => session.Campaign!.Name,
            Screen.Combat when session.Combat is CombatObservation { Phase: CombatPhase.Ended } ended => $"{session.Campaign!.Name}: {Outcome(ended)}",
            Screen.Combat when session.Combat is CombatObservation live => $"{session.Campaign!.Name}: fighting{(live.ActiveActorId is string actor ? $" — {live.Combatants.FirstOrDefault(member => member.Id == actor)?.Name ?? actor}'s turn" : "")}",
            _ => session.Runner!.State.Ended
                ? $"{session.Campaign!.Name}: the adventure is over"
                : $"{session.Campaign!.Name}: {session.Runner.State.Area.Name} [{session.Runner.State.X}, {session.Runner.State.Y}] facing {Facings.Name(session.Runner.State.Facing)}",
        };
    }

    private static JsonObject LiveFight(GameSession session, CombatObservation observation, Func<Definition, string?> imageUrl)
    {
        CampaignRunner runner = session.Runner!;
        PendingCombatState pending = session.CombatMetadata!;
        RuleSet rules = session.Rules!;
        Definition track = rules.Reference(pending.Combat, "$.track");
        Dictionary<string, (PendingCombatantSource Source, PendingFightMember? Member)> metadata = [];
        for (int index = 0; index < pending.Participants.Count; index++)
        {
            PendingCombatantSource source = pending.Participants[index];
            metadata[source.Id] = (source, index < pending.Members.Count ? pending.Members[index] : null);
        }

        string presentation = session.CombatPresentation(pending.Combat);
        string backdropMode = session.CombatFirstPersonBackdrop(pending.Combat);
        RustyTales.Core.Grids.ProjectedBattlefield? projected = runner.Fights.ProjectedBattlefieldFor(pending);
        bool inPlace = pending.AreaOrigin is { InPlace: true } && projected is not null;
        RustyTales.Presentation.CombatInPlaceFrame? inPlaceFrame = inPlace ? session.ActiveCombatInPlaceFrame : null;
        RustyTales.Presentation.CombatAreaBackdrop? areaBackdrop = !inPlace
            && string.Equals(presentation, "first_person", StringComparison.Ordinal)
            && string.Equals(backdropMode, "area", StringComparison.Ordinal)
            ? session.ActiveCombatAreaBackdrop
            : null;
        CombatField? field = CombatField.ForPending(rules, pending, projected);
        (int fieldWidth, int fieldDepth) = inPlace && field is not null
            ? (field.Width, field.Height)
            : RustyTales.Presentation.CombatScene.FieldSizeFor(presentation, observation, field);

        Func<float, float, float>? inPlaceGroundAt = null;
        Func<float, float, int, float>? inPlaceGroundAtFloor = null;
        if (inPlace)
        {
            Func<float, float, float> fallbackGround = inPlaceFrame is not null
                ? inPlaceFrame.GroundAt
                : (wx, wz) => (float)runner.Grid.GroundAt(runner.State.Area, wx, wz);
            inPlaceGroundAt = (wx, wz) => RustyTales.Core.Grids.AreaCombatProjector.SampleWalkableFloor(projected, wx, wz, fallbackGround);
            inPlaceGroundAtFloor = (wx, wz, floor) => RustyTales.Core.Grids.AreaCombatProjector.SampleWalkableFloor(projected, wx, wz, fallbackGround, floor);
        }

        Dictionary<string, System.Numerics.Vector3> worldSpots = inPlace
            ? RustyTales.Presentation.CombatScene.WorldSpotsForInPlace(observation, projected!.WorldOriginX, projected.WorldOriginY, inPlaceGroundAt, inPlaceGroundAtFloor)
            : areaBackdrop is not null
                ? RustyTales.Presentation.CombatScene.WorldSpotsForAreaBackdrop(observation, areaBackdrop)
                : RustyTales.Presentation.CombatScene.WorldSpotsFor(presentation, observation, field);
        string fieldMetric = pending.Combat.Json.TryGetProperty("field", out JsonElement fieldJson)
            && fieldJson.TryGetProperty("metric", out JsonElement metricEl)
            && metricEl.GetString() is string metricName
            ? metricName
            : "chebyshev";
        string? decisionActorId = observation.PendingDecision?.ActorId;
        string? turnActorId = observation.ActiveActorId;
        string? highlightedActorId = decisionActorId ?? turnActorId;
        JsonArray members = new(observation.Combatants.Select(member => LiveMember(session, observation, member, highlightedActorId, track, metadata, imageUrl, worldSpots)).ToArray());

        JsonObject fieldObj = new()
        {
            ["width"] = fieldWidth,
            ["depth"] = fieldDepth,
            ["hasGrid"] = field is not null,
            ["mode"] = field?.Zones == true ? "zones" : "grid",
            ["metric"] = fieldMetric,
            ["movementUnit"] = field?.MovementUnit ?? "cells",
            ["stride"] = field?.StrideMetres,
            ["strideCells"] = field?.StrideCells,
            ["terrain"] = new JsonArray((field?.Terrain ?? new Dictionary<Cell, Terrain>())
                .Select(entry => (JsonNode)new JsonObject
                {
                    ["x"] = entry.Key.X,
                    ["y"] = entry.Key.Y,
                    ["floor"] = entry.Key.Floor,
                    ["key"] = entry.Value.Key.ToString(),
                    ["name"] = entry.Value.Name,
                    ["passable"] = entry.Value.Passable,
                    ["blocksSight"] = entry.Value.BlocksSight,
                    ["cost"] = entry.Value.Cost,
                }).ToArray()),
            ["blockedEdges"] = new JsonArray((field?.BlockedEdges ?? new Dictionary<(Cell From, Cell To), RustyTales.Core.Grids.BlockedEdge>())
                .OrderBy(entry => entry.Key.From.Floor)
                .ThenBy(entry => entry.Key.From.Y)
                .ThenBy(entry => entry.Key.From.X)
                .ThenBy(entry => entry.Key.To.Floor)
                .ThenBy(entry => entry.Key.To.Y)
                .ThenBy(entry => entry.Key.To.X)
                .Select(entry => (JsonNode)new JsonObject
                {
                    ["from"] = new JsonObject { ["x"] = entry.Key.From.X, ["y"] = entry.Key.From.Y, ["floor"] = entry.Key.From.Floor },
                    ["to"] = new JsonObject { ["x"] = entry.Key.To.X, ["y"] = entry.Key.To.Y, ["floor"] = entry.Key.To.Floor },
                    ["blocksMovement"] = entry.Value.BlocksMovement,
                    ["blocksSight"] = entry.Value.BlocksSight,
                }).ToArray()),
            ["triggers"] = CombatFieldTriggers(pending),
            ["effects"] = new JsonArray(observation.ActiveFields.Select(effect => (JsonNode)new JsonObject
            {
                ["id"] = effect.Id,
                ["kind"] = effect.Kind,
                ["name"] = effect.Name,
                ["ownerId"] = effect.OwnerId,
                ["ownerSide"] = effect.OwnerSide,
                ["remainingRounds"] = effect.RemainingRounds,
                ["blocksMovement"] = effect.BlocksMovement,
                ["blocksSight"] = effect.BlocksSight,
                ["affects"] = effect.Affects,
                ["color"] = effect.Color,
                ["fx"] = effect.Fx,
                ["cells"] = new JsonArray(effect.Cells.Select(cell => (JsonNode)new JsonObject
                {
                    ["x"] = cell.X,
                    ["y"] = cell.Y,
                }).ToArray()),
            }).ToArray()),
        };

        if (inPlace && projected!.GroundHeights is float[,] groundHeights)
        {
            JsonArray heightsArray = [];
            int ghW = groundHeights.GetLength(0);
            int ghH = groundHeights.GetLength(1);
            for (int y = 0; y < ghH; y++)
            {
                for (int x = 0; x < ghW; x++)
                {
                    heightsArray.Add(Math.Round(groundHeights[x, y], 4));
                }
            }

            fieldObj["groundHeights"] = heightsArray;
        }

        if (field is { HasMultiStory: true })
        {
            fieldObj["floorLevels"] = new JsonArray(field.FloorHeights
                .OrderBy(e => e.Key.Floor)
                .ThenBy(e => e.Key.Y)
                .ThenBy(e => e.Key.X)
                .Select(e => (JsonNode)new JsonObject
                {
                    ["x"] = e.Key.X,
                    ["y"] = e.Key.Y,
                    ["floor"] = e.Key.Floor,
                    ["height"] = Math.Round(e.Value, 4),
                }).ToArray());
            fieldObj["verticalLinks"] = new JsonArray(field.VerticalLinks
                .OrderBy(e => e.Key.Floor)
                .ThenBy(e => e.Key.Y)
                .ThenBy(e => e.Key.X)
                .SelectMany(e => e.Value.Select(to => (JsonNode)new JsonObject
                {
                    ["from"] = new JsonObject { ["x"] = e.Key.X, ["y"] = e.Key.Y, ["floor"] = e.Key.Floor },
                    ["to"] = new JsonObject { ["x"] = to.X, ["y"] = to.Y, ["floor"] = to.Floor },
                })).ToArray());
        }

        JsonObject cameraObj;
        if (inPlace)
        {
            WorldCameraSpec camSpec = WorldCameraDomain.ResolveFor(runner);
            bool camOrtho = inPlaceFrame?.IsOrthographic ?? camSpec.IsOrthographic;
            double camYaw = inPlaceFrame?.CameraYawDegrees ?? camSpec.Yaw;
            double camPitch = inPlaceFrame?.CameraPitchDegrees ?? camSpec.Pitch;
            double camFov = inPlaceFrame?.CameraFovDegrees ?? ContinuousAreaConfig.ResolveFov(runner.State.Area, runner.State.Campaign);
            double orthoHeight = inPlaceFrame?.OrthoHeight ?? 0.0;
            System.Numerics.Vector3 camTarget;
            System.Numerics.Vector3 camPos;

            if (inPlaceFrame is not null)
            {
                camTarget = inPlaceFrame.CameraTarget;
                camPos = inPlaceFrame.CameraPosition;
            }
            else if (camOrtho)
            {
                int areaW = runner.State.Area.Json.TryGetProperty("terrain", out _)
                    ? AreaTerrain.Of(rules, runner, runner.State.Area).Width
                    : Math.Max(fieldWidth, runner.Grid.Map(runner.State.Area).Width);
                int areaH = runner.State.Area.Json.TryGetProperty("terrain", out _)
                    ? AreaTerrain.Of(rules, runner, runner.State.Area).Height
                    : Math.Max(fieldDepth, runner.Grid.Map(runner.State.Area).Height);
                float fx = pending.AreaOrigin!.Value.X + 0.5f;
                float fz = pending.AreaOrigin.Value.Y + 0.5f;
                float fy = inPlaceGroundAt is not null ? inPlaceGroundAt(fx, fz) : 0f;
                var layout = new RustyTales.Presentation.Scene.AreaLayout(1f, 0.5f, areaW, areaH, null, SmoothGround: true);
                var orthoParams = new RustyTales.Presentation.Scene.OrthographicWorldCameraParams(
                    YawDegrees: camSpec.Yaw,
                    PitchDegrees: camSpec.Pitch,
                    ExplicitOrthoSize: camSpec.OrthoSize,
                    Zoom: camSpec.Zoom,
                    Distance: camSpec.Distance,
                    ClampBounds: camSpec.ClampBounds,
                    PanX: camSpec.PanX,
                    PanZ: camSpec.PanZ,
                    TargetOverride: camSpec.TargetOverride is { } t ? new System.Numerics.Vector3((float)t.X, (float)t.Y, (float)t.Z) : null,
                    IsClassicOverhead: camSpec.IsClassicOverhead);
                var orthoFrame = RustyTales.Presentation.Scene.WorldCamera.BuildOrthographicFrame(
                    layout,
                    new System.Numerics.Vector3(fx, fy, fz),
                    orthoParams,
                    16.0 / 9.0,
                    camSpec.IsClassicOverhead ? null : inPlaceGroundAt);
                camTarget = orthoFrame.Target;
                camPos = orthoFrame.Pose.Position;
                orthoHeight = orthoFrame.OrthoHeight;
            }
            else
            {
                float fx = pending.AreaOrigin!.Value.X + 0.5f;
                float fz = pending.AreaOrigin.Value.Y + 0.5f;
                float fy = (inPlaceGroundAt is not null ? inPlaceGroundAt(fx, fz) : 0f) + 0.5f;
                camTarget = new System.Numerics.Vector3(fx, fy, fz);
                camPos = camTarget;
            }

            cameraObj = new JsonObject
            {
                ["inPlace"] = true,
                ["orthographic"] = camOrtho,
                ["pitch"] = Math.Round(camPitch, 4),
                ["yaw"] = Math.Round(camYaw, 4),
                ["fov"] = Math.Round(camFov, 4),
                ["orthoHeight"] = Math.Round(orthoHeight, 4),
                ["target"] = new JsonArray(
                    Math.Round(camTarget.X, 4),
                    Math.Round(camTarget.Y, 4),
                    Math.Round(camTarget.Z, 4)),
                ["position"] = new JsonArray(
                    Math.Round(camPos.X, 4),
                    Math.Round(camPos.Y, 4),
                    Math.Round(camPos.Z, 4)),
                ["worldOrigin"] = new JsonObject
                {
                    ["x"] = projected!.WorldOriginX,
                    ["y"] = projected.WorldOriginY,
                },
                ["cellSize"] = Math.Round(projected.CellSize, 4),
                ["fill"] = RustyTales.Presentation.CombatScene.Fill,
            };
        }
        else if (areaBackdrop is not null)
        {
            cameraObj = new JsonObject
            {
                ["orthographic"] = false,
                ["pitch"] = Math.Round(areaBackdrop.CameraPitchDegrees, 4),
                ["yaw"] = Math.Round(areaBackdrop.CameraYawDegrees, 4),
                ["fov"] = Math.Round(areaBackdrop.CameraFovDegrees, 4),
                ["figureScale"] = Math.Round(areaBackdrop.Scale, 4),
                ["position"] = new JsonArray(
                    Math.Round(areaBackdrop.CameraPosition.X, 4),
                    Math.Round(areaBackdrop.CameraPosition.Y, 4),
                    Math.Round(areaBackdrop.CameraPosition.Z, 4)),
                ["fill"] = RustyTales.Presentation.CombatScene.Fill,
            };
        }
        else
        {
            cameraObj = new JsonObject
            {
                ["orthographic"] = presentation == "tactical",
                ["pitch"] = presentation == "tactical" ? RustyTales.Presentation.CombatScene.TacticalPitch : presentation == "first_person" ? 4.0 : 12.0,
                ["fov"] = presentation == "first_person" ? 36.0 : presentation == "side_view" ? 34.0 : 36.0,
                ["fill"] = RustyTales.Presentation.CombatScene.Fill,
            };
        }

        JsonObject fight = new()
        {
            ["encounter"] = pending.Encounter.Name,
            ["presentation"] = presentation,
            ["inPlace"] = inPlace,
            ["canDisengage"] = observation.CanDisengage,
            ["worldOrigin"] = inPlace
                ? new JsonObject
                {
                    ["x"] = projected!.WorldOriginX,
                    ["y"] = projected.WorldOriginY,
                }
                : null,
            ["cellSize"] = inPlace ? Math.Round(projected!.CellSize, 4) : 1.0,
            ["firstPersonBackdrop"] = backdropMode,
            ["boardWidth"] = CombatRunner.BoardWidth(pending.Combat),
            ["field"] = fieldObj,
            ["camera"] = cameraObj,
            ["track"] = track.Name,
            ["trackId"] = track.QualifiedId,
            ["phase"] = observation.Phase.ToString().ToLowerInvariant(),
            ["round"] = observation.Round,
            ["timeStop"] = observation.TimeStop is CombatTimeStopState ts
                ? new JsonObject
                {
                    ["actorId"] = ts.ActorId,
                    ["actorSide"] = ts.ActorSide,
                    ["remainingRounds"] = ts.RemainingRounds,
                    ["affects"] = ts.Affects,
                }
                : null,
            ["lighting"] = observation.Lighting is CombatLightingState cl
                ? new JsonObject
                {
                    ["name"] = cl.Name,
                    ["ambient"] = cl.Ambient,
                    ["tint"] = cl.Tint,
                    ["darkness"] = cl.Darkness,
                    ["lightRadius"] = cl.LightRadius,
                    ["sun"] = cl.Sun,
                    ["remainingRounds"] = cl.RemainingRounds,
                }
                : null,
            ["activeActorId"] = highlightedActorId,
            ["decisionActorId"] = decisionActorId,
            ["turnActorId"] = turnActorId,
            ["done"] = observation.Phase == CombatPhase.Ended,
            ["stopped"] = session.Runner?.Fights.WaitsForClock ?? false,
            ["outcome"] = observation.Phase == CombatPhase.Ended ? Outcome(observation) : null,
            ["winner"] = observation.Winner,
            ["fledSide"] = observation.FledSide,
            ["members"] = members,
            ["decision"] = observation.PendingDecision is CombatDecision decision ? Decision(decision, rules, imageUrl) : null,
            ["events"] = CombatFeedbackEvents(observation, track),
            ["log"] = Strings(observation.Facts
                .Where(fact => session.VerboseJournal || !fact.TraceOnly)
                .TakeLast(14)
                .Select(fact => fact.Describe())),
        };
        return fight;
    }

    private static JsonArray CombatFieldTriggers(PendingCombatState pending)
    {
        JsonArray list = [];
        if (!pending.Encounter.Json.TryGetProperty("triggers", out JsonElement triggersEl)
            || triggersEl.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        HashSet<int> fired = [.. pending.Continuation.FiredTriggers];
        int index = 0;
        foreach (JsonElement trigger in triggersEl.EnumerateArray())
        {
            if (trigger.ValueKind == JsonValueKind.Object
                && trigger.TryGetProperty("at", out JsonElement atEl)
                && atEl.ValueKind == JsonValueKind.Array
                && atEl.GetArrayLength() == 2
                && atEl[0].TryGetInt32(out int tx)
                && atEl[1].TryGetInt32(out int ty))
            {
                list.Add((JsonNode)new JsonObject
                {
                    ["id"] = trigger.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()
                        : $"trigger_{index}",
                    ["x"] = tx,
                    ["y"] = ty,
                    ["side"] = trigger.TryGetProperty("side", out JsonElement sideEl) && sideEl.ValueKind == JsonValueKind.String
                        ? sideEl.GetString()
                        : null,
                    ["triggered"] = fired.Contains(index),
                });
            }

            index++;
        }

        return list;
    }

    private static JsonArray CombatFeedbackEvents(CombatObservation observation, Definition primaryTrack)
    {
        List<JsonNode> events = [];
        int total = observation.Facts.Count;
        int start = Math.Max(0, total - 60);
        string? recentCritTarget = null;
        int recentCritIndex = -10;

        for (int index = start; index < total; index++)
        {
            CombatFact fact = observation.Facts[index];
            string desc = fact.Describe();
            switch (fact.Kind)
            {
                case "check":
                {
                    string? targetId = fact.TargetIds.FirstOrDefault();
                    bool isCrit = fact is CheckFact cf
                        ? cf.Result.Tier == "critical_success"
                        : desc.EndsWith(": critical_success.", StringComparison.Ordinal);
                    bool isMiss = fact is CheckFact cf2
                        ? !cf2.Result.Success
                        : desc.EndsWith(": failure.", StringComparison.Ordinal) || desc.EndsWith(": critical_failure.", StringComparison.Ordinal);
                    bool isCritFail = fact is CheckFact cf3
                        ? cf3.Result.Tier == "critical_failure"
                        : desc.EndsWith(": critical_failure.", StringComparison.Ordinal);
                    if (isCrit)
                    {
                        recentCritTarget = targetId;
                        recentCritIndex = index;
                    }
                    else if (isMiss && !string.IsNullOrEmpty(targetId))
                    {
                        events.Add(new JsonObject
                        {
                            ["index"] = index,
                            ["kind"] = "miss",
                            ["targetId"] = targetId,
                            ["text"] = isCritFail ? "CRIT MISS" : "MISS",
                        });
                    }

                    break;
                }
                case "damage":
                {
                    string? targetId = fact.SubjectIds.FirstOrDefault();
                    if (!string.IsNullOrEmpty(targetId))
                    {
                        decimal amount = fact is DamageFact df ? df.Amount : ParseFactAmount(desc, " loses ");
                        bool isCrit = index - recentCritIndex <= 3 && (recentCritTarget is null || recentCritTarget == targetId);
                        string suffix = fact is DamageFact df2
                            ? (df2.Track.QualifiedId == primaryTrack.QualifiedId ? "" : $" {df2.Track.Name}")
                            : "";
                        events.Add(new JsonObject
                        {
                            ["index"] = index,
                            ["kind"] = isCrit ? "crit" : "damage",
                            ["targetId"] = targetId,
                            ["amount"] = (double)amount,
                            ["text"] = isCrit ? $"CRIT -{Number(amount)}{suffix}!" : $"-{Number(amount)}{suffix}",
                        });
                    }

                    break;
                }
                case "heal":
                {
                    string? targetId = fact.SubjectIds.FirstOrDefault();
                    if (!string.IsNullOrEmpty(targetId))
                    {
                        decimal amount = fact is HealFact hf ? hf.Amount : ParseFactAmount(desc, " regains ");
                        events.Add(new JsonObject
                        {
                            ["index"] = index,
                            ["kind"] = "heal",
                            ["targetId"] = targetId,
                            ["amount"] = (double)amount,
                            ["text"] = $"+{Number(amount)}",
                        });
                    }

                    break;
                }
                case "condition_applied":
                {
                    string? targetId = fact.SubjectIds.FirstOrDefault();
                    string condName = fact is ConditionFact cond ? cond.Condition : ParseConditionName(desc);
                    if (!string.IsNullOrEmpty(targetId)
                        && !string.IsNullOrEmpty(condName)
                        && !string.Equals(condName, "hit", StringComparison.OrdinalIgnoreCase))
                    {
                        events.Add(new JsonObject
                        {
                            ["index"] = index,
                            ["kind"] = "condition",
                            ["targetId"] = targetId,
                            ["text"] = $"+{condName}",
                        });
                    }

                    break;
                }
                case "defeated":
                {
                    string? targetId = fact.SubjectIds.FirstOrDefault();
                    if (!string.IsNullOrEmpty(targetId))
                    {
                        events.Add(new JsonObject
                        {
                            ["index"] = index,
                            ["kind"] = "defeated",
                            ["targetId"] = targetId,
                            ["text"] = "DOWN!",
                        });
                    }

                    break;
                }
                case "escaped":
                {
                    string? targetId = fact.SubjectIds.FirstOrDefault();
                    if (!string.IsNullOrEmpty(targetId))
                    {
                        events.Add(new JsonObject
                        {
                            ["index"] = index,
                            ["kind"] = "flee",
                            ["targetId"] = targetId,
                            ["text"] = "FLED",
                        });
                    }

                    break;
                }
            }
        }

        return new JsonArray(events.ToArray());
    }

    private static decimal ParseFactAmount(string description, string marker)
    {
        int at = description.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
        {
            return 0;
        }

        string rest = description[(at + marker.Length)..];
        int end = rest.IndexOf(' ');
        string token = end >= 0 ? rest[..end] : rest.TrimEnd('.');
        return decimal.TryParse(token, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal value) ? value : 0;
    }

    private static string ParseConditionName(string description)
    {
        const string marker = " is ";
        int at = description.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
        {
            return "";
        }

        string rest = description[(at + marker.Length)..].TrimEnd('.');
        int forAt = rest.IndexOf(" for ", StringComparison.Ordinal);
        return forAt >= 0 ? rest[..forAt] : rest;
    }

    private static JsonObject LiveMember(GameSession session, CombatObservation observation, CombatantObservation member, string? highlightedActorId, Definition track, Dictionary<string, (PendingCombatantSource Source, PendingFightMember? Member)> metadata, Func<Definition, string?> imageUrl, Dictionary<string, System.Numerics.Vector3> worldSpots)
    {
        RuleSet rules = session.Rules!;
        bool hasMeta = metadata.TryGetValue(member.Id, out (PendingCombatantSource Source, PendingFightMember? Member) info);
        if (!hasMeta && string.IsNullOrEmpty(member.DefinitionId))
        {
            throw new InvalidOperationException($"Live combat observation contains unknown combatant ID '{member.Id}'.");
        }

        decimal? value = member.Tracks.TryGetValue(track.Id, out decimal? current)
            ? current
            : member.Tracks.TryGetValue(track.QualifiedId, out decimal? qualifiedCurrent) ? qualifiedCurrent : null;
        string? definitionId = member.FormId ?? member.DefinitionId ?? (hasMeta ? info.Member?.DefinitionId : null);
        Definition? kind = definitionId is not null
            ? rules.Find(DefinitionTypes.Character, definitionId, out _)
            : hasMeta && info.Member?.ClassId is string classId ? rules.Find(DefinitionTypes.Class, classId, out _) : null;
        Definition? icon = kind is null
            ? null
            : !member.Identified && rules.UnknownIcons.TryGetValue(kind, out Definition? unknownIcon)
                ? unknownIcon
                : rules.Icons.TryGetValue(kind, out Definition? shown) ? shown : null;
        int? partyIndex = hasMeta ? info.Source.PartyIndex(session.Runner!.State) : null;
        Character? partyCharacter = member.FormId is null && partyIndex is int pi && pi < session.Runner!.State.Party.Count
            ? session.Runner.State.Party[pi]
            : null;
        decimal? maxVital = hasMeta && info.Member?.Max is decimal maxNum ? maxNum : null;
        bool trulyDefeated = member.Defeated && !member.Escaped;
        string status = member.Escaped ? "fled" : trulyDefeated ? "defeated" : "standing";
        ResolvedPortrait? resolvedPortrait = PortraitResolver.Resolve(
            rules,
            partyCharacter,
            partyCharacter?.Portrait,
            defeated: trulyDefeated,
            vitalCurrent: value,
            vitalMax: maxVital,
            activeConditions: member.Conditions,
            acting: member.Id == highlightedActorId);
        Definition? portrait = resolvedPortrait?.Asset ?? partyCharacter?.Portrait;
        string portraitState = member.Escaped ? "fled" : (resolvedPortrait?.State ?? (trulyDefeated ? "dead" : "normal"));
        Definition? figureSheet = partyCharacter is not null
            ? CharacterFigure.SheetOf(rules, partyCharacter)
            : null;
        return new JsonObject
        {
            ["id"] = member.Id,
            ["name"] = member.Name,
            ["side"] = member.Side,
            ["group"] = member.Group,
            ["row"] = member.Row,
            ["depth"] = member.Depth,
            ["identified"] = member.Identified,
            ["summoned"] = member.Summoned,
            ["partyIndex"] = partyIndex,
            ["controller"] = member.Controller.ToString().ToLowerInvariant(),
            ["defeated"] = trulyDefeated,
            ["escaped"] = member.Escaped,
            ["status"] = status,
            ["acting"] = member.Id == highlightedActorId,
            ["turning"] = member.Id == observation.ActiveActorId,
            ["value"] = value is decimal valueNumber ? (double)valueNumber : null,
            ["max"] = maxVital is decimal maximum ? (double)maximum : null,
            ["conditions"] = member.ConditionNames is not null
                ? Strings(member.ConditionNames)
                : member.Conditions is not null
                    ? Strings(ConditionDisplayNames(rules, member.Conditions))
                    : new JsonArray(),
            ["conditionIds"] = member.Conditions is not null ? Strings(member.Conditions) : new JsonArray(),
            ["conditionIcons"] = ConditionIconsFor(rules, member.Conditions, imageUrl),
            ["budget"] = new JsonObject(member.Budget.Select(entry => KeyValuePair.Create(entry.Key, (JsonNode?)entry.Value))),
            ["position"] = member.Position is Cell position
                ? position.Floor != 0
                    ? new JsonObject { ["x"] = position.X, ["y"] = position.Y, ["floor"] = position.Floor }
                    : new JsonObject { ["x"] = position.X, ["y"] = position.Y }
                : null,
            ["footprint"] = new JsonObject { ["width"] = member.FootprintWidth, ["height"] = member.FootprintHeight },
            ["worldPos"] = worldSpots.TryGetValue(member.Id, out System.Numerics.Vector3 spot)
                ? new JsonObject { ["x"] = Math.Round(spot.X, 4), ["y"] = Math.Round(spot.Y, 4), ["z"] = Math.Round(spot.Z, 4) }
                : null,
            ["icon"] = icon?.QualifiedId,
            ["iconPicture"] = icon is null ? null : Picture(rules, icon, imageUrl),
            ["portraitPicture"] = portrait is null ? null : Picture(rules, portrait, imageUrl),
            ["portraitState"] = portraitState,
            ["figurePicture"] = figureSheet is null ? null : Picture(rules, figureSheet, imageUrl),
        };
    }

    private static JsonObject Decision(CombatDecision decision, RuleSet rules, Func<Definition, string?> imageUrl)
    {
        return new JsonObject
        {
            ["id"] = decision.Id,
            ["kind"] = decision.Kind.ToString().ToLowerInvariant(),
            ["actorId"] = decision.ActorId,
            ["round"] = decision.Round,
            ["actions"] = new JsonArray(decision.Actions.Select(choice => ActionChoice(choice, rules, imageUrl)).ToArray()),
            ["unavailableActions"] = decision.UnavailableActions is null
                ? null
                : new JsonArray(decision.UnavailableActions.Select(u => (JsonNode)new JsonObject
                {
                    ["id"] = u.Id,
                    ["actionId"] = u.ActionId,
                    ["name"] = u.Name,
                    ["spellId"] = u.SpellId,
                    ["iconPicture"] = ActionIcon(rules, u.ActionId, u.SpellId, null, imageUrl),
                    ["cost"] = new JsonObject(u.Cost.Select(entry => KeyValuePair.Create(entry.Key, (JsonNode?)entry.Value))),
                    ["targetKind"] = u.TargetKind,
                    ["range"] = u.Range is decimal r ? (double)r : null,
                    ["reason"] = u.Reason,
                }).ToArray()),
            ["moves"] = new JsonArray(decision.Moves.Select(MoveChoice).ToArray()),
            ["canEndTurn"] = decision.CanEndTurn,
            ["operationOwner"] = decision.OperationOwner,
            ["operationPath"] = decision.OperationPath,
            ["actionId"] = decision.ActionId,
            ["maximumTargets"] = decision.MaximumTargets,
            ["targetBudget"] = decision.TargetBudget is decimal tb ? (double)tb : null,
            ["options"] = decision.Options is null ? null : new JsonArray(decision.Options.Select(DecisionOption).ToArray()),
            ["check"] = decision.Check is CombatCheckState check ? new JsonObject
            {
                ["id"] = check.CheckId,
                ["name"] = rules.Find(DefinitionTypes.Check, check.CheckId, out _)?.Name ?? check.CheckId,
                ["roll"] = (double)check.Roll, ["bonus"] = (double)check.Bonus,
                ["modifier"] = (double)check.Modifier, ["total"] = (double)check.Total,
                ["target"] = (double)check.Target, ["margin"] = (double)check.Margin,
                ["success"] = check.Success, ["tier"] = check.Tier,
            } : null,
        };
    }

    private static JsonObject ActionChoice(CombatActionChoice choice, RuleSet rules, Func<Definition, string?> imageUrl)
    {
        return new JsonObject
        {
            ["id"] = choice.Id,
            ["actionId"] = choice.ActionId,
            ["name"] = choice.Name,
            ["spellId"] = choice.SpellId,
            ["itemId"] = choice.ItemId,
            ["itemCharges"] = choice.ItemCharges,
            ["iconPicture"] = ActionIcon(rules, choice.ActionId, choice.SpellId, choice.ItemId, imageUrl),
            ["cost"] = new JsonObject(choice.Cost.Select(entry => KeyValuePair.Create(entry.Key, (JsonNode?)entry.Value))),
            ["spellCosts"] = choice.SpellCosts is null ? null : new JsonArray(choice.SpellCosts.Select(entry => (JsonNode)new JsonObject
            {
                ["trackId"] = entry.Key,
                ["name"] = rules.TryTrack(entry.Key, out Definition? track, out _) ? track!.Name : entry.Key,
                ["cost"] = (double)entry.Value,
            }).ToArray()),
            ["targetKind"] = choice.TargetKind,
            ["targetMode"] = choice.TargetMode,
            ["portionCount"] = choice.PortionCount,
            ["powerMin"] = choice.PowerMin,
            ["powerMax"] = choice.PowerMax,
            ["powerDefault"] = choice.PowerDefault,
            ["isMove"] = choice.IsMoveAction,
            ["range"] = choice.Range is decimal rangeValue ? (double)rangeValue : null,
            ["targets"] = new JsonArray(choice.Targets.Select(target => new JsonObject
            {
                ["id"] = target.Id, ["name"] = target.Name, ["side"] = target.Side,
                ["group"] = target.Group, ["row"] = target.Row, ["depth"] = target.Depth, ["identified"] = target.Identified,
                ["defeated"] = target.Defeated && !target.Escaped,
                ["escaped"] = target.Escaped,
                ["status"] = target.Escaped ? "fled" : target.Defeated ? "defeated" : "standing",
                ["track"] = target.Track is decimal current ? (double)current : null,
                ["max"] = target.MaximumTrack is decimal maximum ? (double)maximum : null,
                ["position"] = target.Position is Cell position
                    ? position.Floor != 0
                        ? new JsonObject { ["x"] = position.X, ["y"] = position.Y, ["floor"] = position.Floor }
                        : new JsonObject { ["x"] = position.X, ["y"] = position.Y }
                    : null,
            }).ToArray()),
            ["moves"] = new JsonArray(choice.Moves.Select(MoveChoice).ToArray()),
            ["freeMoves"] = choice.FreeMoves is null ? null : new JsonArray(choice.FreeMoves.Select(MoveChoice).ToArray()),
        };
    }

    private static JsonObject CellProjection(Cell cell) => cell.Floor != 0
        ? new JsonObject { ["x"] = cell.X, ["y"] = cell.Y, ["floor"] = cell.Floor }
        : new JsonObject { ["x"] = cell.X, ["y"] = cell.Y };

    private static JsonObject MoveChoice(CombatMoveChoice move) => new()
    {
        ["destination"] = CellProjection(move.Destination),
        ["path"] = new JsonArray(move.Path.Select(cell => (JsonNode)CellProjection(cell)).ToArray()),
        ["cost"] = move.Cost,
        ["targetIds"] = move.TargetIds is null ? null : new JsonArray(move.TargetIds.Select(targetId => (JsonNode)targetId).ToArray()),
    };

    private static JsonObject DecisionOption(CombatDecisionOption option) => new()
    {
        ["id"] = option.Id, ["name"] = option.Name, ["kind"] = option.Kind,
        ["qualifiedId"] = option.QualifiedId, ["targetId"] = option.TargetId,
        ["trackId"] = option.TrackId, ["cost"] = (double)option.Cost,
        ["bonus"] = option.Bonus is decimal bonus ? (double)bonus : null,
        ["reroll"] = option.Reroll, ["score"] = option.Score is decimal score ? (double)score : null,
    };

    private static string Outcome(CombatObservation observation)
    {
        return observation.Winner is int winner
            ? winner == 0 ? "The party won." : "The party lost."
            : observation.FledSide is int fled ? fled == 0 ? "The party fled." : "The foes fled." : "The fight ended.";
    }

    private static JsonObject Modules(ModuleInstaller installer)
    {
        string library = InstalledModules.DefaultDirectory();
        Dictionary<string, InstalledSources.Entry> record = InstalledSources.Read(library);
        return new JsonObject
        {
            ["activity"] = installer.Activity,
            ["received"] = installer.Received,
            ["expected"] = installer.Expected,
            ["previewSource"] = installer.PreviewSource,
            ["preview"] = new JsonArray(installer.Preview.Select(offer => (JsonNode)new JsonObject
            {
                ["id"] = offer.Id,
                ["version"] = offer.Version,
                ["kind"] = offer.Kind,
                ["title"] = offer.Title,
                ["provenance"] = offer.Provenance,
                ["requires"] = Strings(offer.Requires),
            }).ToArray()),
            ["updates"] = new JsonArray(installer.Updates.Select(update => (JsonNode)new JsonObject
            {
                ["id"] = update.Id,
                ["installed"] = update.Installed,
                ["available"] = update.Available,
                ["source"] = update.Source,
            }).ToArray()),
            ["installed"] = new JsonArray(InstalledModules.In(library, [])
                .Select(Path.GetFileName)
                .Select(name => InstalledName().Match(name!))
                .Where(match => match.Success)
                .Select(match => (JsonNode)new JsonObject
                {
                    ["id"] = match.Groups[1].Value,
                    ["version"] = match.Groups[2].Value,
                    ["source"] = record.TryGetValue(match.Groups[1].Value, out InstalledSources.Entry? entry) ? entry.Releases : null,
                }).ToArray()),
            ["messages"] = Strings(installer.Messages),
        };
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(.+)-(\d+\.\d+\.\d+)\.rpak$")]
    private static partial System.Text.RegularExpressions.Regex InstalledName();

    private static JsonArray Strings(IEnumerable<string> lines) => new(lines.Select(line => (JsonNode)line).ToArray());

    /// <summary>A skin as the panels apply it: its colours, fonts, micro-assets, and pictures as media objects with their slices.</summary>
    private static JsonObject Skin(ModuleSet set, Definition skin, Func<Definition, string?> imageUrl, Func<Definition, string?> fontUrl)
    {
        RuleSet rules = set.Rules!;
        JsonObject colors = [];
        if (skin.Json.TryGetProperty("colors", out JsonElement given))
        {
            foreach (JsonProperty color in given.EnumerateObject())
            {
                colors[color.Name] = color.Value.GetString();
            }
        }

        JsonObject? Nine(string part) => skin.Json.TryGetProperty(part, out JsonElement nine)
            ? new JsonObject { ["picture"] = Picture(rules, rules.Reference(skin, $"$.{part}.picture"), imageUrl), ["slice"] = nine.GetProperty("slice").GetInt32() }
            : null;
        JsonObject? Whole(string part) => skin.Json.TryGetProperty(part, out _) ? Picture(rules, rules.Reference(skin, $"$.{part}"), imageUrl) : null;
        JsonObject? PortraitFrame(string part) => skin.Json.TryGetProperty(part, out JsonElement pf)
            ? pf.ValueKind == JsonValueKind.Object ? Nine(part) : Whole(part)
            : null;
        JsonObject? FontSlot(string part)
        {
            if (!skin.Json.TryGetProperty(part, out _)
                || rules.TryReference(skin, $"$.{part}") is not Definition fontAsset
                || fontUrl(fontAsset) is not string url)
            {
                return null;
            }

            string file = fontAsset.Json.GetProperty("file").GetString()!;
            string format = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".woff2" => "woff2",
                ".woff" => "woff",
                ".otf" => "opentype",
                _ => "truetype",
            };
            string family = $"tales-font-{SanitizeCssIdent(fontAsset.QualifiedId)}";
            return new JsonObject
            {
                ["id"] = fontAsset.QualifiedId,
                ["family"] = family,
                ["url"] = url,
                ["format"] = format,
            };
        }

        JsonObject fonts = new()
        {
            ["body"] = FontSlot("body_font"),
            ["heading"] = FontSlot("heading_font"),
            ["mono"] = FontSlot("mono_font"),
        };

        JsonArray? spellSchools = null;
        if (skin.Json.TryGetProperty("spell_schools", out JsonElement schoolsEl) && schoolsEl.ValueKind == JsonValueKind.Array)
        {
            spellSchools = [];
            int idx = 0;
            foreach (JsonElement schoolEl in schoolsEl.EnumerateArray())
            {
                Definition? schoolIcon = rules.TryReference(skin, $"$.spell_schools[{idx}].icon");
                Definition? schoolPage = rules.TryReference(skin, $"$.spell_schools[{idx}].page");
                spellSchools.Add((JsonNode)new JsonObject
                {
                    ["id"] = schoolEl.GetProperty("id").GetString(),
                    ["name"] = schoolEl.GetProperty("name").GetString(),
                    ["color"] = schoolEl.TryGetProperty("color", out JsonElement colEl) && colEl.ValueKind == JsonValueKind.String ? colEl.GetString() : null,
                    ["iconPicture"] = schoolIcon is not null ? Picture(rules, schoolIcon, imageUrl) : null,
                    ["pagePicture"] = schoolPage is not null ? Picture(rules, schoolPage, imageUrl) : null,
                });
                idx++;
            }
        }

        string minimapShape = skin.Json.TryGetProperty("minimap_shape", out JsonElement msEl) && msEl.ValueKind == JsonValueKind.String
            ? msEl.GetString()!
            : "square";
        double? hudBackdropOpacity = skin.Json.TryGetProperty("hud_backdrop_opacity", out JsonElement opEl) && opEl.ValueKind == JsonValueKind.Number
            ? Math.Clamp(opEl.GetDouble(), 0.0, 1.0)
            : null;

        return new JsonObject
        {
            ["id"] = skin.QualifiedId,
            ["name"] = skin.Json.GetProperty("name").GetString(),
            ["colors"] = colors,
            ["fonts"] = fonts,
            ["panel"] = Whole("panel"),
            ["frame"] = Nine("frame"),
            ["button"] = Nine("button"),
            ["hudChrome"] = Nine("hud_chrome"),
            ["hudBackdropOpacity"] = hudBackdropOpacity,
            ["hudFlankLeft"] = Whole("hud_flank_left"),
            ["hudFlankRight"] = Whole("hud_flank_right"),
            ["hudCenterCap"] = Whole("hud_center_cap"),
            ["hudDivider"] = Whole("hud_divider"),
            ["portraitFrame"] = PortraitFrame("portrait_frame"),
            ["portraitActiveFrame"] = PortraitFrame("portrait_active_frame"),
            ["hotbarSlot"] = Nine("hotbar_slot"),
            ["hotbarSlotActive"] = Nine("hotbar_slot_active"),
            ["minimapShape"] = minimapShape,
            ["minimapBezel"] = Whole("minimap_bezel"),
            ["spellbookBackground"] = Whole("spellbook_background"),
            ["inventoryBackground"] = Whole("inventory_background"),
            ["journalBackground"] = Whole("journal_background"),
            ["spellSchools"] = spellSchools,
            ["title"] = Whole("title"),
            ["reticle"] = Whole("reticle"),
            ["cursor"] = Whole("cursor"),
            ["marker"] = Whole("marker"),
            ["layoutPreset"] = SkinLayout.ResolvePreset(skin),
            ["rightStack"] = SkinLayout.ResolveRightStack(skin),
            ["rightMapSide"] = SkinLayout.ResolveRightMapSide(skin),
            ["showControls"] = SkinLayout.ResolveShowControls(skin),
            ["showHotbar"] = SkinLayout.ResolveShowHotbar(skin),
            ["showPortraits"] = SkinLayout.ResolveShowPortraits(skin),
            ["hasSounds"] = skin.Json.TryGetProperty("sounds", out _),
        };
    }

    /// <summary>
    /// Resolves the FPS primary-fire action ID for the current area: prefers a party-body <c>timed_action</c>
    /// whose <c>uses</c> tag matches the party leader's currently equipped weapon (so switching weapons via hotbar
    /// automatically switches click-to-fire), falling back to <c>area.continuous.primary_action</c> or the body's
    /// first declared <c>timed_action</c>.
    /// </summary>
    private static string? ResolvePrimaryAction(CampaignRunner runner, CampaignState state)
    {
        string? configured = ContinuousAreaConfig.IsContinuous(state.Area)
            ? ContinuousAreaConfig.Read(state.Area).PrimaryAction
            : null;
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = null;
        }

        IReadOnlyList<TimedAction> partyActions = [];
        if (TacticsDomain.Find(state.Domains) is not null)
        {
            Definition? areaTactics = runner.Rules.OfType(TacticsTypes.Tactics)
                .FirstOrDefault(t => runner.Rules.Reference(t, "$.area") == state.Area);
            if (areaTactics is not null)
            {
                TacticsArea setup = TacticsArea.Read(runner.Rules, areaTactics, state.Area);
                if (setup.Placements.FirstOrDefault(p => p.Party) is BodyPlacement partyPlacement)
                {
                    partyActions = TimedAction.Of(runner.Rules, partyPlacement.Body);
                }
            }
        }

        if (partyActions.Count > 0 && TacticsDomain.ActiveLeader(state) is Character leader)
        {
            string? MatchFor(IEnumerable<ItemCopy> items)
            {
                foreach (ItemCopy copy in items)
                {
                    List<TimedAction> matches = partyActions
                        .Where(action => action.Uses is string tag && runner.Rules.HasTag(copy.Item, tag))
                        .ToList();
                    if (matches.Count == 0)
                    {
                        continue;
                    }

                    if (configured is not null
                        && matches.FirstOrDefault(a =>
                            string.Equals(a.Definition.Id, configured, StringComparison.Ordinal)
                            || string.Equals(a.Definition.QualifiedId, configured, StringComparison.Ordinal)) is TimedAction preferred)
                    {
                        return preferred.Definition.Id;
                    }

                    return matches[0].Definition.Id;
                }

                return null;
            }

            if (HotbarDomain.ResolveActiveSlot(runner.Rules, state, leader, out ItemCopy? activeSlotItem) is not null
                && activeSlotItem is not null
                && MatchFor([activeSlotItem]) is string activeSlotAction)
            {
                return activeSlotAction;
            }

            IEnumerable<ItemCopy> weapons = leader.Equipment.Copies.Where(copy =>
                copy.Item.Json.TryGetProperty("kind", out JsonElement k)
                && string.Equals(k.GetString(), "weapon", StringComparison.Ordinal));
            if (MatchFor(weapons) is string weaponAction)
            {
                return weaponAction;
            }

            if (MatchFor(leader.Equipment.Copies) is string itemAction)
            {
                return itemAction;
            }
        }

        return configured ?? partyActions.FirstOrDefault()?.Definition.Id;
    }

    private static JsonArray ProjectFpsHotbarItems(CampaignRunner runner, CampaignState state, Func<Definition, string?> imageUrl)
    {
        JsonArray result = [];
        if (!ContinuousAreaConfig.IsContinuous(state.Area))
        {
            return result;
        }

        ContinuousAreaConfig cfg = ContinuousAreaConfig.Read(state.Area);
        RuleSet rules = runner.Rules;
        Character? leader = TacticsDomain.ActiveLeader(state);

        if (cfg.HotbarSlots is { Count: > 0 } configuredSlots)
        {
            string? activeSlot = leader is not null
                ? HotbarDomain.ResolveActiveSlot(rules, state, leader, out _)
                : null;
            for (int i = 0; i < configuredSlots.Count; i++)
            {
                string slotId = configuredSlots[i];
                ItemCopy? slotted = leader is not null ? HotbarDomain.EquippedInSlot(rules, leader, slotId) : null;
                Definition? def = slotted?.Item;
                bool isActive = slotted is not null
                    && activeSlot is not null
                    && string.Equals(activeSlot, slotId, StringComparison.OrdinalIgnoreCase);
                JsonObject? icon = null;
                if (def is not null
                    && ((def.Json.TryGetProperty("icon", out JsonElement iEl) && iEl.ValueKind == JsonValueKind.String && rules.Find(DefinitionTypes.Asset, iEl.GetString()!, out _, def.Module) is Definition iAsset)
                        || (def.Json.TryGetProperty("picture", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String && rules.Find(DefinitionTypes.Asset, pEl.GetString()!, out _, def.Module) is Definition iAsset2 && (iAsset = iAsset2) is not null)))
                {
                    icon = Picture(rules, iAsset, imageUrl);
                }

                result.Add((JsonNode)new JsonObject
                {
                    ["slot"] = i + 1,
                    ["slotId"] = slotId,
                    ["token"] = slotId,
                    ["id"] = def?.QualifiedId ?? slotId,
                    ["name"] = slotted?.DisplayName ?? def?.Name ?? slotId,
                    ["owned"] = slotted is not null,
                    ["equipped"] = isActive,
                    ["active"] = isActive,
                    ["charges"] = slotted?.Charges,
                    ["icon"] = icon,
                });
            }

            return result;
        }

        IReadOnlyList<string>? configured = cfg.HotbarItems;
        if (configured is null || configured.Count == 0)
        {
            return result;
        }
        for (int i = 0; i < configured.Count; i++)
        {
            string token = configured[i];
            bool Matches(ItemCopy copy) =>
                string.Equals(copy.Item.Id, token, StringComparison.OrdinalIgnoreCase)
                || string.Equals(copy.Item.QualifiedId, token, StringComparison.OrdinalIgnoreCase)
                || rules.HasTag(copy.Item, token);

            ItemCopy? equipped = leader?.Equipment.Copies.FirstOrDefault(Matches);
            ItemCopy? owned = equipped
                ?? leader?.Pack.Copies.FirstOrDefault(Matches)
                ?? state.Inventory.Copies.FirstOrDefault(Matches);
            Definition? def = owned?.Item ?? rules.Find(DefinitionTypes.Item, token, out _);
            JsonObject? icon = null;
            if (def is not null
                && ((def.Json.TryGetProperty("icon", out JsonElement iEl) && iEl.ValueKind == JsonValueKind.String && rules.Find(DefinitionTypes.Asset, iEl.GetString()!, out _, def.Module) is Definition iAsset)
                    || (def.Json.TryGetProperty("picture", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String && rules.Find(DefinitionTypes.Asset, pEl.GetString()!, out _, def.Module) is Definition iAsset2 && (iAsset = iAsset2) is not null)))
            {
                icon = Picture(rules, iAsset, imageUrl);
            }
            result.Add((JsonNode)new JsonObject
            {
                ["slot"] = i + 1,
                ["token"] = token,
                ["id"] = def?.QualifiedId ?? token,
                ["name"] = owned?.DisplayName ?? def?.Name ?? token,
                ["owned"] = owned is not null,
                ["equipped"] = equipped is not null,
                ["charges"] = owned?.Charges,
                ["icon"] = icon,
            });
        }

        return result;
    }

    /// <summary>First-person held-weapon viewmodel projected from the party leader's active equipped item and running tactical action.</summary>
    private static JsonObject? Viewmodel(CampaignRunner runner, CampaignState state, Func<Definition, string?> imageUrl)
    {
        RuleSet rules = runner.Rules;
        Character? leader = TacticsDomain.ActiveLeader(state);
        if (leader is null)
        {
            return null;
        }

        // Suppress the 2D weapon sprite overlay when the area/campaign opts into unified 3D headless body viewmodel
        // and the active pointman has a rigged_glb or parahuman figure (#11961).
        if (ContinuousAreaConfig.UseRiggedFpsViewmodel(state.Area, state.Campaign)
            && CharacterFigure.SheetOf(rules, leader) is Definition leaderSheet
            && leaderSheet.Json.TryGetProperty("figure", out JsonElement figEl)
            && figEl.TryGetProperty("kind", out JsonElement figKindEl)
            && figKindEl.ValueKind == JsonValueKind.String
            && figKindEl.GetString() is RustyTales.Sdk.Presentation.RendererKinds.RiggedGlb or RustyTales.Sdk.Presentation.RendererKinds.Parahuman)
        {
            return null;
        }

        ItemCopy? equipped;
        string? activeSlotId = HotbarDomain.ResolveActiveSlot(rules, state, leader, out ItemCopy? activeSlotItem);
        if (activeSlotId is not null && activeSlotItem is not null)
        {
            equipped = rules.ViewmodelSourceOf(activeSlotItem.Item) is not null ? activeSlotItem : null;
        }
        else
        {
            equipped = leader.Equipment.Copies.FirstOrDefault(copy =>
                    rules.ViewmodelSourceOf(copy.Item) is not null
                    && copy.Item.Json.TryGetProperty("kind", out JsonElement k)
                    && string.Equals(k.GetString(), "weapon", StringComparison.Ordinal))
                ?? leader.Equipment.Copies.FirstOrDefault(copy => rules.ViewmodelSourceOf(copy.Item) is not null);
        }
        if (equipped is null
            || rules.ViewmodelSourceOf(equipped.Item) is not Definition vmSource
            || !vmSource.Json.TryGetProperty("viewmodel", out JsonElement vm))
        {
            return null;
        }

        Definition? sheetAsset = rules.TryReference(vmSource, "$.viewmodel.sheet");
        if (sheetAsset is null || Picture(rules, sheetAsset, imageUrl) is not JsonObject sheetPic)
        {
            return null;
        }

        // Attach every named animation from the sheet so the UI can play idle/windup/fire/reload/raise.
        JsonObject allAnims = [];
        if (rules.PictureStill(sheetAsset) is Definition still
            && still.Json.TryGetProperty("animations", out JsonElement animationsEl)
            && animationsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty anim in animationsEl.EnumerateObject())
            {
                allAnims[anim.Name] = AnimationObject(anim.Value);
            }
        }

        sheetPic["animations"] = allAnims;

        JsonObject? muzzleFlash = rules.TryReference(vmSource, "$.viewmodel.muzzle_flash") is Definition flashAsset
            ? Picture(rules, flashAsset, imageUrl)
            : null;

        Dictionary<string, string> clipMap = new(StringComparer.Ordinal);
        if (vm.TryGetProperty("clips", out JsonElement clipsEl) && clipsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in clipsEl.EnumerateObject())
            {
                if (entry.Value.GetString() is string target && !string.IsNullOrWhiteSpace(target))
                {
                    clipMap[entry.Name] = target;
                }
            }
        }

        string phase = "idle";
        string? actionId = null;
        long phaseElapsedMs = 0;
        long phaseDurationMs = 0;
        bool bodyMoving = false;
        (bool holdingWindup, double charge) = TacticsDomain.LeaderHoldState(runner);
        if (TacticsDomain.Find(state.Domains) is TacticsState tactics
            && tactics.Areas.TryGetValue(state.Area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies)
            && TacticsArea.Find(rules, state.Area.QualifiedId) is TacticsArea setup
            && setup.Party is BodyPlacement partyPlacement
            && bodies.TryGetValue(partyPlacement.Id, out TacticalBody? partyBody))
        {
            bodyMoving = partyBody.Motion is { Kind: not "turn" };
            RunningAction? running = partyBody.Actors.Values.Select(a => a.Action).FirstOrDefault(a => a is not null);
            if (running is not null)
            {
                phase = running.PhaseName;
                actionId = running.Action;
                phaseElapsedMs = Math.Max(0, state.Clock.PresentMs - running.PhaseStartMs);
                phaseDurationMs = running.Phase >= 0 && running.Phase < running.Durations.Count ? running.Durations[running.Phase] : 0;
                if (!holdingWindup && running.Charge > 0m)
                {
                    charge = Math.Clamp((double)running.Charge, 0.0, 1.0);
                }
            }
        }

        bool moving = bodyMoving || runner.HeldInputs.Any(h => h is "forward" or "back" or "strafe_left" or "strafe_right" or "strafe-left" or "strafe-right");

        string ResolveClip(string stateName)
        {
            if (clipMap.TryGetValue(stateName, out string? mapped) && allAnims.ContainsKey(mapped))
            {
                return mapped;
            }

            if (allAnims.ContainsKey(stateName))
            {
                return stateName;
            }

            string[] fallbacks = stateName switch
            {
                "effect" => ["fire", "attack", "idle"],
                "commit" => ["fire", "windup", "idle"],
                "windup" => ["windup", "fire", "idle"],
                "recovery" => ["reload", "recovery", "idle"],
                _ => ["idle"],
            };
            foreach (string candidate in fallbacks)
            {
                if (clipMap.TryGetValue(candidate, out string? mappedFallback) && allAnims.ContainsKey(mappedFallback))
                {
                    return mappedFallback;
                }

                if (allAnims.ContainsKey(candidate))
                {
                    return candidate;
                }
            }

            return allAnims.Select(kv => kv.Key).FirstOrDefault() ?? "idle";
        }

        double scale = vm.TryGetProperty("scale", out JsonElement scaleEl) ? Math.Clamp(scaleEl.GetDouble(), 0.25, 3.0) : 1.0;
        double bobAmplitude = vm.TryGetProperty("bob_amplitude", out JsonElement bobEl) ? Math.Clamp(bobEl.GetDouble(), 0.0, 3.0) : 1.0;
        double offsetX = vm.TryGetProperty("offset_x", out JsonElement offXEl) ? Math.Clamp(offXEl.GetDouble(), -50.0, 50.0) : 0.0;
        double offsetY = vm.TryGetProperty("offset_y", out JsonElement offEl) ? Math.Clamp(offEl.GetDouble(), -50.0, 50.0) : 0.0;
        double swayAmplitude = vm.TryGetProperty("sway_amplitude", out JsonElement swayEl) ? Math.Clamp(swayEl.GetDouble(), 0.0, 3.0) : 1.0;
        string motionProfile = vm.TryGetProperty("motion_profile", out JsonElement mpEl) && mpEl.ValueKind == JsonValueKind.String
            ? mpEl.GetString()!
            : "none";
        WorldPose? lookPose = ContinuousWorldDomain.ActivePose(state);
        double lookYaw = lookPose is not null ? Math.Round(lookPose.Value.Yaw, 4) : (int)state.Facing * 90.0;
        double lookPitch = lookPose is not null ? Math.Round(lookPose.Value.Pitch, 4) : 0.0;

        return new JsonObject
        {
            ["itemId"] = equipped.Item.QualifiedId,
            ["itemName"] = equipped.DisplayName,
            ["sheet"] = sheetPic,
            ["muzzleFlash"] = muzzleFlash,
            ["phase"] = phase,
            ["actionId"] = actionId,
            ["clip"] = ResolveClip(phase),
            ["phaseElapsedMs"] = phaseElapsedMs,
            ["phaseDurationMs"] = phaseDurationMs,
            ["moving"] = moving,
            ["holding"] = holdingWindup,
            ["charge"] = Math.Round(Math.Clamp(charge, 0.0, 1.0), 4),
            ["scale"] = scale,
            ["bobAmplitude"] = bobAmplitude,
            ["offsetX"] = offsetX,
            ["offsetY"] = offsetY,
            ["swayAmplitude"] = swayAmplitude,
            ["motionProfile"] = motionProfile,
            ["lookYaw"] = lookYaw,
            ["lookPitch"] = lookPitch,
        };
    }

    private static string SanitizeCssIdent(string raw)
    {
        StringBuilder sb = new(raw.Length);
        foreach (char c in raw)
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-');
        }

        return sb.ToString();
    }

    private static JsonObject? EnrichPanelIcons(RuleSet rules, JsonObject slices, Func<Definition, string?> imageUrl, out bool hasDynamicIcon)
    {
        hasDynamicIcon = false;
        if (slices["panels"] is JsonArray panels && panels.Count > 0)
        {
            foreach (JsonNode? entry in panels)
            {
                if (entry is JsonObject panelObj)
                {
                    string panelModule = panelObj["module"]?.GetValue<string>() ?? "";
                    ResolvePanelActionIcons(rules, panelObj, panelModule, imageUrl, ref hasDynamicIcon);
                }
            }
        }

        JsonObject iconMap = [];
        if (hasDynamicIcon && slices["scripts"] is JsonNode scriptsNode)
        {
            CollectScriptIconPictures(rules, scriptsNode, iconMap, imageUrl);
        }

        if (hasDynamicIcon && slices["views"] is JsonNode viewsNode)
        {
            CollectScriptIconPictures(rules, viewsNode, iconMap, imageUrl);
        }

        if (slices["hotbar"] is JsonNode hotbarNode)
        {
            CollectScriptIconPictures(rules, hotbarNode, iconMap, imageUrl);
        }

        return iconMap.Count > 0 ? iconMap : null;
    }

    private static void ResolvePanelActionIcons(RuleSet rules, JsonNode? node, string panelModule, Func<Definition, string?> imageUrl, ref bool hasDynamicIcon)
    {
        if (node is JsonObject obj)
        {
            if (obj["icon"] is JsonValue iconVal && iconVal.TryGetValue(out string? iconStr) && !string.IsNullOrWhiteSpace(iconStr))
            {
                if (iconStr.Contains('{', StringComparison.Ordinal))
                {
                    hasDynamicIcon = true;
                }
                else
                {
                    string qualified = iconStr.Contains(':', StringComparison.Ordinal) || string.IsNullOrEmpty(panelModule)
                        ? iconStr
                        : $"{panelModule}:{iconStr}";
                    if (rules.Find(DefinitionTypes.Asset, qualified, out _) is Definition asset
                        && Media.Problem("picture", asset) is null
                        && Picture(rules, asset, imageUrl) is JsonObject pic)
                    {
                        obj["iconPicture"] = pic;
                    }
                }
            }

            if (obj["backdrop"] is JsonValue backdropVal && backdropVal.TryGetValue(out string? backdropStr) && !string.IsNullOrWhiteSpace(backdropStr))
            {
                string qualified = backdropStr.Contains(':', StringComparison.Ordinal) || string.IsNullOrEmpty(panelModule)
                    ? backdropStr
                    : $"{panelModule}:{backdropStr}";
                if (rules.Find(DefinitionTypes.Asset, qualified, out _) is Definition asset
                    && Media.Problem("picture", asset) is null
                    && Picture(rules, asset, imageUrl) is JsonObject pic)
                {
                    obj["backdropPicture"] = pic;
                }
            }

            foreach (KeyValuePair<string, JsonNode?> kv in obj.ToList())
            {
                if (kv.Key is not ("iconPicture" or "backdropPicture"))
                {
                    ResolvePanelActionIcons(rules, kv.Value, panelModule, imageUrl, ref hasDynamicIcon);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                ResolvePanelActionIcons(rules, item, panelModule, imageUrl, ref hasDynamicIcon);
            }
        }
    }

    private static void CollectScriptIconPictures(RuleSet rules, JsonNode? node, JsonObject iconMap, Func<Definition, string?> imageUrl)
    {
        if (node is JsonValue val && val.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) && text.Contains(':', StringComparison.Ordinal))
        {
            if (!iconMap.ContainsKey(text)
                && rules.Find(DefinitionTypes.Asset, text, out _) is Definition asset
                && Media.Problem("picture", asset) is null
                && Picture(rules, asset, imageUrl) is JsonObject pic)
            {
                iconMap[text] = pic;
            }
        }
        else if (node is JsonObject obj)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in obj)
            {
                CollectScriptIconPictures(rules, kv.Value, iconMap, imageUrl);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                CollectScriptIconPictures(rules, item, iconMap, imageUrl);
            }
        }
    }

    private static void EnrichFormationProjection(
        CampaignRunner runner,
        RuleSet rules,
        CampaignState state,
        JsonObject slices,
        Func<Definition, string?> imageUrl)
    {
        if (slices["formation"] is not JsonObject formation
            || formation["positions"] is not JsonArray positions)
        {
            return;
        }

        string? askSpeaker = runner.Asking.AskPrompt()?.Speaker;
        foreach (JsonNode? entry in positions)
        {
            if (entry is not JsonObject posObj)
            {
                continue;
            }

            string? memberName = posObj["member"] is JsonValue mv && mv.TryGetValue(out string? s) ? s : null;
            if (string.IsNullOrEmpty(memberName))
            {
                posObj["portrait"] = null;
                continue;
            }

            Character? character = state.Party.FirstOrDefault(m => string.Equals(m.Name, memberName, StringComparison.Ordinal));
            if (character is null)
            {
                posObj["portrait"] = null;
                continue;
            }

            bool speaking = askSpeaker is not null
                && string.Equals(askSpeaker, character.Name, StringComparison.OrdinalIgnoreCase);
            bool acting = posObj["action"] is JsonObject;
            ResolvedPortrait? resolved = PortraitResolver.Resolve(rules, character, speaking: speaking, acting: acting);
            Definition? activePortrait = resolved?.Asset ?? character.Portrait;
            posObj["portrait"] = activePortrait is Definition portrait ? Picture(rules, portrait, imageUrl) : null;
            if (resolved is not null)
            {
                posObj["portrait_state"] = resolved.State;
            }

            if (posObj["conditions"] is JsonArray conds)
            {
                foreach (JsonNode? condNode in conds)
                {
                    if (condNode is JsonObject condObj
                        && condObj["icon"] is JsonValue iconVal
                        && iconVal.TryGetValue(out string? iconId)
                        && !string.IsNullOrWhiteSpace(iconId)
                        && rules.Find(DefinitionTypes.Asset, iconId, out _) is Definition iconAsset
                        && Media.Problem("picture", iconAsset) is null
                        && Picture(rules, iconAsset, imageUrl) is JsonObject iconPic)
                    {
                        condObj["iconPicture"] = iconPic;
                    }
                }
            }
        }
    }

    private static JsonObject? ActionIcon(RuleSet rules, string? actionId, string? spellId, string? itemId, Func<Definition, string?> imageUrl)
    {
        if (!string.IsNullOrEmpty(spellId)
            && rules.Find(DefinitionTypes.Spell, spellId, out _) is Definition spellDef
            && rules.SpellIcons.TryGetValue(spellDef, out Definition? spellIcon))
        {
            return Picture(rules, spellIcon, imageUrl);
        }

        if (!string.IsNullOrEmpty(itemId)
            && rules.Find(DefinitionTypes.Item, itemId, out _) is Definition itemDef
            && rules.ItemIcons.TryGetValue(itemDef, out Definition? itemIcon))
        {
            return Picture(rules, itemIcon, imageUrl);
        }

        if (!string.IsNullOrEmpty(actionId)
            && rules.Find(DefinitionTypes.Action, actionId, out _) is Definition actionDef
            && rules.ActionIcons.TryGetValue(actionDef, out Definition? actionIcon))
        {
            return Picture(rules, actionIcon, imageUrl);
        }

        return null;
    }

    private static IReadOnlyList<string> ConditionDisplayNames(RuleSet rules, IReadOnlyList<string> conditionIds) =>
        conditionIds.Select(id =>
            rules.Find(DefinitionTypes.Condition, id, out _) is Definition cond && !string.IsNullOrWhiteSpace(cond.Name)
                ? cond.Name
                : id).ToList();

    private static JsonArray ConditionIconsFor(RuleSet rules, IReadOnlyList<string>? conditionNames, Func<Definition, string?> imageUrl)
    {
        if (conditionNames is null || conditionNames.Count == 0 || rules.ConditionIcons.Count == 0)
        {
            return [];
        }

        List<JsonNode> list = [];
        foreach (string raw in conditionNames)
        {
            Definition? cond = rules.Find(DefinitionTypes.Condition, raw, out _)
                ?? rules.OfType(DefinitionTypes.Condition).FirstOrDefault(c =>
                    string.Equals(c.Id, raw, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.Name, raw, StringComparison.OrdinalIgnoreCase));
            if (cond is not null && rules.ConditionIcons.TryGetValue(cond, out Definition? icon))
            {
                JsonObject? pic = Picture(rules, icon, imageUrl);
                if (pic is not null)
                {
                    list.Add(new JsonObject
                    {
                        ["id"] = cond.QualifiedId,
                        ["name"] = cond.Name,
                        ["iconPicture"] = pic,
                    });
                }
            }
        }

        return new JsonArray(list.ToArray());
    }

    /// <summary>
    /// How the panels show an asset in a picture slot, whatever its media: the
    /// image URL, the image's pixel size, and for a sheet the size of a frame
    /// and the first animation it plays. Null when the image can't be shown.
    /// </summary>
    private static JsonObject? Picture(RuleSet rules, Definition asset, Func<Definition, string?> imageUrl)
    {
        if (rules.PictureStill(asset) is not Definition still
            || imageUrl(still) is not string url
            || !rules.ImageSizes.TryGetValue(still, out (int Width, int Height) imageSize))
        {
            return null;
        }

        (int width, int height) = imageSize;
        JsonArray? frame = Media.MediaOf(still) == "sheet" && still.Json.GetProperty("frame_size") is JsonElement size
            ? new JsonArray(size[0].GetInt32(), size[1].GetInt32())
            : null;
        JsonObject? animation = null;
        if (frame is not null && still.Json.TryGetProperty("animations", out JsonElement animations) && animations.EnumerateObject().FirstOrDefault() is { Value.ValueKind: JsonValueKind.Object } first)
        {
            animation = AnimationObject(first.Value);
        }

        return new JsonObject
        {
            ["url"] = url,
            ["width"] = width,
            ["height"] = height,
            ["frame"] = frame,
            ["animation"] = animation,
            ["sampling"] = Media.SamplingOf(still),
        };
    }

    private static JsonObject AnimationObject(JsonElement animEl)
    {
        RustyTales.Sdk.Presentation.SheetAnimationClip clip = RustyTales.Sdk.Presentation.SheetAnimationTiming.Parse(animEl);
        JsonObject obj = new()
        {
            ["frames"] = new JsonArray(clip.Frames.Select(f => (JsonNode)f).ToArray()),
            ["fps"] = clip.EffectiveFps,
            ["loop"] = clip.Loop,
        };
        if (clip.HasExplicitDelays)
        {
            obj["frameDelaysMs"] = new JsonArray(clip.FrameDelaysMs.Select(ms => (JsonNode)ms).ToArray());
        }

        if (clip.LoopFrom > 0)
        {
            obj["loopFrom"] = clip.LoopFrom;
        }

        return obj;
    }

    private static JsonObject VignetteMetadata(GameSession session, RuleSet rules, Definition vignette)
    {
        LiveVignetteState? live = session.ActiveVignette is LiveVignetteState active
            && string.Equals(active.VignetteId, vignette.QualifiedId, StringComparison.Ordinal)
            ? active
            : null;
        if (live is null)
        {
            live = VignetteSequence.Create(rules, vignette).Snapshot();
        }

        JsonObject obj = new()
        {
            ["id"] = vignette.QualifiedId,
            ["name"] = vignette.Json.TryGetProperty("name", out JsonElement vn) ? vn.GetString() : vignette.Id,
            ["beatIndex"] = live.BeatIndex,
            ["beatCount"] = live.BeatCount,
            ["skippable"] = live.BeatSkippable,
            ["finished"] = live.Finished,
        };
        if (!string.IsNullOrEmpty(live.Text))
        {
            obj["text"] = live.Text;
        }

        if (!string.IsNullOrEmpty(live.Speaker))
        {
            obj["speaker"] = live.Speaker;
        }

        return obj;
    }

    /// <summary>
    /// A member's tracks as values for bars and text. A vital track is one a
    /// combat is fought on, so a portrait can show it.
    /// </summary>
    private static JsonArray SheetValues(RuleSet rules, Character character)
    {
        Evaluator evaluator = new(rules, null);
        Creature creature = character.ToCreature();
        return new JsonArray(rules.OfType(DefinitionTypes.Derived)
            .Where(stat => stat.Json.TryGetProperty("show_on_sheet", out JsonElement shown) && shown.GetBoolean())
            .Select(stat => (JsonNode)new JsonObject
            {
                ["name"] = stat.Name,
                ["value"] = evaluator.Stat(creature, stat.Id).ToString(),
            }).ToArray());
    }

    private static JsonArray Tracks(RuleSet rules, Character character, Func<Definition, string?> imageUrl)
    {
        HashSet<Definition> fought = rules.OfType(DefinitionTypes.Combat)
            .Select(combat => rules.Reference(combat, "$.track"))
            .ToHashSet();
        HashSet<Definition> spellCostTracks = [];
        foreach (Definition spell in rules.OfType(DefinitionTypes.Spell))
        {
            if (spell.Json.TryGetProperty("cost", out JsonElement costEl) && costEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty costProp in costEl.EnumerateObject())
                {
                    if (rules.TryReference(spell, $"$.cost.{costProp.Name}") is Definition costTrack)
                    {
                        spellCostTracks.Add(costTrack);
                    }
                }
            }
        }

        return new JsonArray(CharacterSheet.Tracks(rules, character).Select(track => (JsonNode)new JsonObject
        {
            ["id"] = track.Track.QualifiedId,
            ["name"] = track.Track.Name,
            ["current"] = track.Current is decimal current ? (double)current : null,
            ["max"] = track.Max is decimal max ? (double)max : null,
            ["vital"] = fought.Contains(track.Track),
            ["spellResource"] = !fought.Contains(track.Track) && spellCostTracks.Contains(track.Track),
            ["iconPicture"] = rules.TrackIcons.TryGetValue(track.Track, out Definition? icon) ? Picture(rules, icon, imageUrl) : null,
        }).ToArray());
    }

    private static JsonArray Spells(
        RuleSet rules,
        IEnumerable<Definition> spells,
        Func<Definition, string?> imageUrl,
        Character? character = null,
        IReadOnlyDictionary<string, FieldSpellOffer>? fieldOffers = null)
    {
        Evaluator? evaluator = character is not null ? new Evaluator(rules, null) : null;
        Creature? creature = character?.ToCreature();

        return new JsonArray(spells.Select(spell =>
        {
            string? school = spell.Json.TryGetProperty("school", out JsonElement schoolEl) && schoolEl.ValueKind == JsonValueKind.String
                ? schoolEl.GetString()
                : null;
            int? tier = spell.Json.TryGetProperty("tier", out JsonElement tierEl) && tierEl.TryGetInt32(out int tVal)
                ? tVal
                : null;
            string? description = spell.Json.TryGetProperty("description", out JsonElement descEl) && descEl.ValueKind == JsonValueKind.String
                ? descEl.GetString()
                : null;
            bool hasField = spell.Json.TryGetProperty("field", out JsonElement fieldEl) && fieldEl.ValueKind == JsonValueKind.Object;
            bool hasCombat = spell.Json.TryGetProperty("effect", out JsonElement effectEl) && effectEl.ValueKind == JsonValueKind.Object;
            string? target = hasField && fieldEl.TryGetProperty("target", out JsonElement targetEl) && targetEl.ValueKind == JsonValueKind.String
                ? targetEl.GetString()
                : null;

            double? primaryCost = null;
            List<string> costParts = [];
            bool canAfford = true;
            string? affordReason = null;

            if (spell.Json.TryGetProperty("cost", out JsonElement costEl) && costEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty cp in costEl.EnumerateObject())
                {
                    Definition? trackDef = rules.TryReference(spell, $"$.cost.{cp.Name}");
                    string trackLabel = trackDef?.Name ?? cp.Name;
                    decimal? amount = null;
                    if (cp.Value.ValueKind == JsonValueKind.Number && cp.Value.TryGetDecimal(out decimal n))
                    {
                        amount = n;
                    }
                    else if (cp.Value.ValueKind == JsonValueKind.String)
                    {
                        string raw = cp.Value.GetString()!;
                        if (decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal parsed))
                        {
                            amount = parsed;
                        }
                        else if (evaluator is not null && creature is not null)
                        {
                            try
                            {
                                amount = Math.Max(0m, evaluator.Evaluate(rules.Expression(spell, $"$.cost.{cp.Name}"), new Scope(creature, null)).Number);
                            }
                            catch
                            {
                                // Leave dynamic cost unevaluated when context-dependent.
                            }
                        }
                    }

                    if (amount is decimal val)
                    {
                        primaryCost ??= (double)val;
                        costParts.Add($"{Number(val)} {trackLabel}");
                        if (character is not null && trackDef is not null && canAfford)
                        {
                            decimal current = character.Tracks.TryGetValue(trackDef.Id, out TrackValue? tv) && tv?.Current is decimal cur ? cur : 0m;
                            if (current < val)
                            {
                                canAfford = false;
                                affordReason = $"Needs {Number(val)} {trackLabel} (has {Number(current)}).";
                            }
                        }
                    }
                }
            }

            FieldSpellOffer? fieldOffer = fieldOffers is not null && fieldOffers.TryGetValue(spell.QualifiedId, out FieldSpellOffer? found)
                ? found
                : null;
            bool canCast = fieldOffer is not null ? fieldOffer.CanCast : canAfford;
            string? reason = fieldOffer is not null ? fieldOffer.Reason : affordReason;

            int powerMin = fieldOffer?.PowerMin ?? 1;
            int powerMax = fieldOffer?.PowerMax ?? 1;
            int powerDefault = fieldOffer?.PowerDefault ?? 1;
            if (fieldOffer is null && creature is not null && spell.Json.TryGetProperty("power", out _))
            {
                SpellPowerBounds bounds = SpellPower.ResolveBounds(rules, creature, spell, null);
                powerMin = bounds.Min;
                powerMax = bounds.Max;
                powerDefault = bounds.Default;
            }

            return (JsonNode)new JsonObject
            {
                ["id"] = spell.QualifiedId,
                ["name"] = spell.Name,
                ["school"] = school,
                ["tier"] = tier,
                ["cost"] = primaryCost,
                ["costLabel"] = costParts.Count > 0 ? string.Join(", ", costParts) : null,
                ["target"] = target,
                ["description"] = description,
                ["hasField"] = hasField,
                ["hasCombat"] = hasCombat,
                ["canCast"] = canCast,
                ["reason"] = reason,
                ["powerMin"] = powerMin,
                ["powerMax"] = powerMax,
                ["powerDefault"] = powerDefault,
                ["iconPicture"] = rules.SpellIcons.TryGetValue(spell, out Definition? icon) ? Picture(rules, icon, imageUrl) : null,
            };
        }).ToArray());
    }

    internal static JsonObject Member(RuleSet rules, Character character, Func<Definition, string?> imageUrl, CampaignRunner? runner = null)
    {
        ViewPresentation? view = runner?.ViewFor(character);
        bool speaking = runner?.Asking.AskPrompt()?.Speaker is string askSpeaker
            && string.Equals(askSpeaker, character.Name, StringComparison.OrdinalIgnoreCase);
        ResolvedPortrait? resolvedPortrait = PortraitResolver.Resolve(rules, character, speaking: speaking);
        Definition? activePortrait = resolvedPortrait?.Asset ?? character.Portrait;
        string activePortraitState = resolvedPortrait?.State ?? "normal";
        IReadOnlyList<FieldSpellOffer>? fieldSpellList = runner?.Spells.FieldSpellsOf(character);
        Dictionary<string, FieldSpellOffer>? fieldOffersById = fieldSpellList?.ToDictionary(o => o.Spell.QualifiedId, StringComparer.Ordinal);
        string? quickSpellId = null;
        string? quickSpellName = null;
        if (runner is not null)
        {
            if (HotbarDomain.Find(runner.State.Domains) is HotbarState hotbarState
                && hotbarState.QuickSpells.TryGetValue(character.Id, out string? qId)
                && !string.IsNullOrWhiteSpace(qId))
            {
                Definition? qDef = rules.Find(DefinitionTypes.Spell, qId, out _);
                quickSpellId = qDef?.QualifiedId ?? qId;
                quickSpellName = qDef?.Name ?? qId;
            }
        }
        JsonObject member = new()
        {
            ["name"] = character.Name,
            ["definition"] = character.Template?.QualifiedId,
            ["race"] = character.Race?.Name,
            ["class"] = character.ClassLevels().Count > 1 ? character.ClassText : character.Class?.Name,
            ["level"] = character.Level,
            ["tracks"] = Tracks(rules, character, imageUrl),
            ["pools"] = new JsonArray(character.Pools.Select(entry => (JsonNode)new JsonObject
            {
                ["id"] = entry.Key,
                ["current"] = (double)entry.Value.Current,
                ["max"] = (double)entry.Value.Max,
            }).ToArray()),
            ["attributes"] = Strings(character.Attributes.Select(attribute => $"{attribute.Key} {Number(attribute.Value)}")),
            ["derived"] = SheetValues(rules, character),
            ["conditions"] = Strings(character.Conditions.Select(condition => string.IsNullOrWhiteSpace(condition.Name) ? condition.QualifiedId : condition.Name)),
            ["conditionIds"] = Strings(character.Conditions.Select(condition => condition.QualifiedId)),
            ["tags"] = Strings(character.Tags.Order(StringComparer.Ordinal)),
            ["traits"] = new JsonObject(character.Traits.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))),
            ["conditionIcons"] = ConditionIconsFor(rules, character.Conditions.Select(c => c.QualifiedId).ToList(), imageUrl),
            ["features"] = Strings(character.Features.Select(feature => feature.Name)),
            ["equipment"] = new JsonArray(character.Equipment.Copies.Select(copy => (JsonNode)new JsonObject
            {
                ["id"] = copy.Item.QualifiedId,
                ["name"] = copy.DisplayName,
                ["identified"] = copy.Identified,
                ["cursed"] = copy.Cursed,
                ["charges"] = copy.Identified ? copy.Charges : null,
            }).ToArray()),
            ["equippableItems"] = runner is null
                ? new JsonArray(rules.OfType(DefinitionTypes.Item)
                    .Where(item => CharacterRules.EquipmentProblem(rules, character, item) is null)
                    .Select(item => (JsonNode)item.QualifiedId)
                    .ToArray())
                : null,
            ["spells"] = Spells(rules, SpellAccess.EffectiveSpells(rules, runner?.State, character), imageUrl, character, fieldOffersById),
            ["quickSpellId"] = quickSpellId,
            ["quickSpellName"] = quickSpellName,
            ["memorisable"] = Spells(rules, SpellAccess.EffectiveSpells(rules, runner?.State, character).Where(spell => CharacterRules.NeedsPreparing(rules, character, spell)), imageUrl, character, fieldOffersById),
            ["memorised"] = Spells(rules, CharacterRules.MemorisedPlan(rules, character), imageUrl, character, fieldOffersById),
            ["memorisedChosen"] = character.Memorised.Count > 0,
            ["prepared"] = Spells(rules, CharacterRules.PreparedLeft(rules, character), imageUrl, character, fieldOffersById),
            ["fieldSpells"] = fieldSpellList is null
                ? null
                : new JsonArray(fieldSpellList.Select(offer => (JsonNode)new JsonObject
                {
                    ["id"] = offer.Spell.QualifiedId,
                    ["name"] = offer.Spell.Name,
                    ["iconPicture"] = rules.SpellIcons.TryGetValue(offer.Spell, out Definition? icon) ? Picture(rules, icon, imageUrl) : null,
                    ["target"] = offer.Target,
                    ["canCast"] = offer.CanCast,
                    ["reason"] = offer.Reason,
                }).ToArray()),
            ["castable"] = Spells(rules, CharacterRules.CastableSpells(rules, character), imageUrl, character, fieldOffersById),
            ["balances"] = Balances(character.Balances, rules),
            ["experience"] = (double)character.Experience,
            ["levelReady"] = CharacterRules.ReadyToLevel(rules, character),
            ["formerClasses"] = !character.HasDormantClasses() ? null : character.UsesFormerClasses ? "called" : "waiting",
            ["portrait"] = activePortrait?.QualifiedId,
            ["portraitPicture"] = activePortrait is Definition portrait ? Picture(rules, portrait, imageUrl) : null,
            ["portraitState"] = activePortraitState,
            ["figurePicture"] = CharacterFigure.SheetOf(rules, character) is Definition figureSheet ? Picture(rules, figureSheet, imageUrl) : null,
            ["perception"] = character.Perception is PerceptionState perception ? new JsonObject
            {
                ["scope"] = perception.Scope,
                ["mode"] = perception.Mode,
            } : null,
            ["view"] = view is ViewPresentation selected ? Presentation(rules, selected, imageUrl) : null,
            ["age"] = character.Age <= 0 ? null : character.Age,
        };
        if (runner is not null)
        {
            Gear(rules, character, runner, member, imageUrl);
        }

        return member;
    }

    /// <summary>
    /// What a member wears and carries, for the inventory panel: each slot's
    /// places, items worn in no slot, their own pack when packs aren't shared,
    /// the weight of it all, and which carried items their classes refuse.
    /// </summary>
    private static void Gear(RuleSet rules, Character character, CampaignRunner runner, JsonObject member, Func<Definition, string?> imageUrl)
    {
        SlotPlacement?[] placed = EquipmentSlots.Place(rules, character.Equipment);
        member["slots"] = new JsonArray(rules.Slots.Select(slot => (JsonNode)new JsonObject
        {
            ["id"] = slot.Id,
            ["name"] = slot.Name,
            ["kinds"] = new JsonArray(slot.Json.GetProperty("kinds").EnumerateArray().Select(kind => (JsonNode)kind.GetString()!).ToArray()),
            ["items"] = new JsonArray(Enumerable.Range(0, EquipmentSlots.CountOf(slot)).Select(position =>
            {
                int index = Array.FindIndex(placed, place => place?.Slot == slot && place.Position == position);
                return index < 0 ? null : (JsonNode)Item(rules, character.Equipment.CopyAt(index), imageUrl, isEquipped: true);
            }).ToArray()),
        }).ToArray());
        member["worn"] = new JsonArray(Enumerable.Range(0, placed.Length)
            .Where(index => placed[index] is null)
            .Select(index => (JsonNode)Item(rules, character.Equipment.CopyAt(index), imageUrl, isEquipped: true))
            .ToArray());
        member["pack"] = runner.Packs.Shared ? null : Cells(rules, character.Pack, imageUrl);
        member["figure"] = CharacterFigure.SheetOf(rules, character)?.QualifiedId;
        Pack carried = runner.Packs.PackOf(runner.State, character);
        decimal weight = character.Equipment.Copies.Concat(runner.Packs.Shared ? [] : character.Pack.Copies)
            .Sum(copy => copy.TotalWeight);
        member["weight"] = weight;
        member["forbidden"] = new JsonArray(carried.Concat(character.Equipment)
            .Distinct()
            .Where(item => CharacterRules.EquipmentProblem(rules, character, item) is not null)
            .Select(item => (JsonNode)item.QualifiedId)
            .ToArray());
    }

    /// <summary>A pack's cells up to its last filled one: an item, or null for an empty cell.</summary>
    private static JsonArray Cells(RuleSet rules, Pack pack, Func<Definition, string?> imageUrl) =>
        new(pack.CopyCells.Select(copy => copy is null ? null : (JsonNode)Item(rules, copy, imageUrl, isEquipped: false)).ToArray());

    /// <summary>An item as the inventory panel shows it: its icon, when its figure gives one, and what it does in a line.</summary>
    private static JsonObject Item(RuleSet rules, ItemCopy copy, Func<Definition, string?> imageUrl, bool isEquipped)
    {
        Definition item = copy.Item;
        List<string> effects = [];
        if (copy.Identified)
        {
            if (item.Json.TryGetProperty("modifiers", out JsonElement modifiers))
            {
                foreach (JsonElement modifier in modifiers.EnumerateArray())
                {
                    string target = modifier.TryGetProperty("stat", out JsonElement stat) ? stat.GetString()!
                        : modifier.TryGetProperty("check", out JsonElement check) ? check.GetString()!
                        : modifier.TryGetProperty("track", out JsonElement track) ? track.GetString()!
                        : modifier.TryGetProperty("damage_type", out JsonElement damageType) ? $"{damageType.GetString()} damage"
                        : "modifier";
                    List<string> parts = [];
                    if (modifier.TryGetProperty("value", out JsonElement value))
                    {
                        parts.Add(value.GetString()!);
                    }

                    if (modifier.TryGetProperty("multiplier", out JsonElement multiplier))
                    {
                        parts.Add($"×{multiplier.GetString()}");
                    }

                    if (parts.Count > 0)
                    {
                        effects.Add($"{target} {string.Join(" ", parts)}");
                    }
                }
            }

            if (item.Json.TryGetProperty("parameters", out JsonElement parameters))
            {
                effects.AddRange(parameters.EnumerateObject().Select(parameter => $"{parameter.Name} {parameter.Value.GetString()}"));
            }
        }

        string? valueText = null;
        decimal? valueNumber = null;
        if (copy.Identified && (copy.CustomCost.HasValue || item.Json.TryGetProperty("cost", out _)))
        {
            if (copy.CustomCost is decimal customCost)
            {
                valueNumber = customCost;
                string? currencyLabel = null;
                if (item.Json.TryGetProperty("currency", out JsonElement currEl) && currEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(currEl.GetString()))
                {
                    string rawCurrency = currEl.GetString()!;
                    currencyLabel = rules.Find(DefinitionTypes.Currency, rawCurrency, out _)?.Name
                        ?? (rawCurrency.Contains(':', StringComparison.Ordinal)
                            ? rawCurrency[(rawCurrency.IndexOf(':', StringComparison.Ordinal) + 1)..]
                            : rawCurrency);
                }

                valueText = string.IsNullOrEmpty(currencyLabel) ? Number(customCost) : $"{Number(customCost)} {currencyLabel}";
            }
            else if (item.Json.TryGetProperty("cost", out JsonElement itemCostEl))
            {
                if (itemCostEl.ValueKind == JsonValueKind.Number && itemCostEl.TryGetDecimal(out decimal scalarCost))
                {
                    valueNumber = scalarCost;
                    string? currencyLabel = null;
                    if (item.Json.TryGetProperty("currency", out JsonElement currEl) && currEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(currEl.GetString()))
                    {
                        string rawCurrency = currEl.GetString()!;
                        currencyLabel = rules.Find(DefinitionTypes.Currency, rawCurrency, out _)?.Name
                            ?? (rawCurrency.Contains(':', StringComparison.Ordinal)
                                ? rawCurrency[(rawCurrency.IndexOf(':', StringComparison.Ordinal) + 1)..]
                                : rawCurrency);
                    }

                    valueText = string.IsNullOrEmpty(currencyLabel) ? Number(scalarCost) : $"{Number(scalarCost)} {currencyLabel}";
                }
                else if (itemCostEl.ValueKind == JsonValueKind.Object)
                {
                    List<string> costParts = [];
                    foreach (JsonProperty cp in itemCostEl.EnumerateObject())
                    {
                        if (cp.Value.ValueKind == JsonValueKind.Number && cp.Value.TryGetDecimal(out decimal amt))
                        {
                            valueNumber ??= amt;
                            costParts.Add($"{Number(amt)} {cp.Name}");
                        }
                    }

                    if (costParts.Count > 0)
                    {
                        valueText = string.Join(", ", costParts);
                    }
                }
            }
        }

        string? description = copy.Identified && item.Json.TryGetProperty("description", out JsonElement descEl) && descEl.ValueKind == JsonValueKind.String
            ? descEl.GetString()
            : null;
        JsonArray tags = item.Json.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array
            ? Strings(tagsEl.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).Order(StringComparer.Ordinal))
            : [];

        JsonObject? propsNode = null;
        if (copy.Identified && copy.Props.Count > 0)
        {
            propsNode = [];
            foreach ((string propKey, Value propVal) in copy.Props)
            {
                propsNode[propKey] = propVal.Type switch
                {
                    ExprType.Number => propVal.Number,
                    ExprType.Boolean => propVal.Boolean,
                    _ => propVal.Text,
                };
            }
        }

        (int itemW, int itemH) = PackRules.ItemSize(item);
        return new JsonObject
        {
            ["id"] = item.QualifiedId,
            ["name"] = copy.DisplayName,
            ["kind"] = item.Json.GetProperty("kind").GetString(),
            ["weight"] = copy.UnitWeight,
            ["width"] = itemW,
            ["height"] = itemH,
            ["value"] = valueText,
            ["valueNumber"] = valueNumber,
            ["count"] = copy.Count,
            ["tags"] = tags,
            ["props"] = propsNode,
            ["description"] = description,
            ["usable"] = copy.Identified && item.Json.TryGetProperty("use", out _),
            ["useTarget"] = copy.Identified && item.Json.TryGetProperty("use", out JsonElement useTargetEl)
                ? (useTargetEl.TryGetProperty("target", out JsonElement targetEl) ? targetEl.GetString() : "ally")
                : null,
            ["combatUsable"] = copy.Identified && ItemProperties.HasCombatUse(item),
            ["identified"] = copy.Identified,
            ["cursed"] = isEquipped ? copy.Cursed : (copy.Identified && copy.Cursed),
            ["charges"] = copy.Identified ? copy.Charges : null,
            ["effects"] = Strings(effects),
            ["icon"] = rules.ItemIcons.TryGetValue(item, out Definition? icon) ? Picture(rules, icon, imageUrl) : null,
        };
    }

    private static JsonObject Presentation(RuleSet rules, ViewPresentation view, Func<Definition, string?> imageUrl)
    {
        return new JsonObject
        {
            ["mode"] = view.Mode,
            ["text"] = view.Text,
            ["picture"] = view.Picture is Definition picture ? Picture(rules, picture, imageUrl) : null,
        };
    }

    private static JsonObject Balances(IReadOnlyDictionary<string, decimal> balances, RuleSet rules)
    {
        JsonObject result = [];
        foreach ((string currency, decimal amount) in balances.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            result[rules.Currencies.TryGetValue(currency, out Definition? definition) ? definition.QualifiedId : currency] = amount;
        }

        return result;
    }

    /// <summary>The area as the CLI's player view draws it, with the party as an arrow; hidden while in pitch darkness.</summary>
    private static JsonObject? MapFog(CampaignRunner runner, AreaMapVisibility visibility)
    {
        if (runner.Grid.IsDarkAtParty())
        {
            return null;
        }

        (int originX, int originY, int winW, int winH) = Lighting.ComputeMapWindow(visibility.Width, visibility.Height, runner.State.X, runner.State.Y);
        JsonArray rows = new();
        if (visibility.Enabled)
        {
            char[] row = new char[winW];
            for (int wy = 0; wy < winH; wy++)
            {
                int y = originY + wy;
                for (int wx = 0; wx < winW; wx++)
                {
                    int x = originX + wx;
                    row[wx] = visibility.IsVisible(x, y)
                        ? 'v'
                        : visibility.IsExplored(x, y) ? 'e' : 'u';
                }

                rows.Add((JsonNode)new string(row));
            }
        }

        JsonObject result = new()
        {
            ["enabled"] = visibility.Enabled,
            ["width"] = winW,
            ["height"] = winH,
            ["rows"] = rows,
        };
        if (winW < visibility.Width || winH < visibility.Height)
        {
            result["originX"] = originX;
            result["originY"] = originY;
            result["fullWidth"] = visibility.Width;
            result["fullHeight"] = visibility.Height;
        }

        return result;
    }

    private static JsonObject Workbench(GameSession session)
    {
        CampaignState? state = session.Runner?.State;
        string? activeEvent = state?.PendingCombat?.Event?.QualifiedId
            ?? state?.PendingCombat?.Encounter.QualifiedId
            ?? state?.PendingMenu?.QualifiedId
            ?? state?.PendingCheck?.QualifiedId
            ?? state?.PendingPay?.QualifiedId
            ?? state?.PendingPrompt?.QualifiedId
            ?? (state is null ? null : session.Runner!.Rules.Domains.OpenGate(state.Domains)?.Opened.QualifiedId)
            ?? state?.ViewEvent?.QualifiedId;

        return new JsonObject
        {
            ["url"] = session.WorkbenchUrl,
            ["screen"] = session.Screen.ToString().ToLowerInvariant(),
            ["module"] = session.Set?.Root?.Id,
            ["campaign"] = session.Campaign?.QualifiedId,
            ["area"] = state?.Area.QualifiedId,
            ["areaName"] = state?.Area.Name,
            ["x"] = state?.X,
            ["y"] = state?.Y,
            ["facing"] = state is null ? null : Facings.Name(state.Facing),
            ["activeEvent"] = activeEvent,
            ["activeActor"] = session.Combat?.ActiveActorId,
        };
    }

    private static JsonObject BuildCodexEntry(CodexEntry entry)
    {
        JsonObject node = new()
        {
            ["id"] = entry.Id,
            ["category"] = entry.Category,
            ["title"] = entry.Title,
            ["text"] = entry.Text,
        };
        if (entry.Status is not null)
        {
            node["status"] = entry.Status;
        }

        if (entry.Steps is { Count: > 0 })
        {
            node["steps"] = new JsonArray(entry.Steps.Select(step => (JsonNode)new JsonObject
            {
                ["text"] = step.Text,
                ["done"] = step.Done,
            }).ToArray());
        }

        return node;
    }

    private static JsonObject BuildJournal(CampaignRunner runner)
    {
        JournalOverview overview = runner.EvaluateJournal();
        return new JsonObject
        {
            ["campaign"] = overview.CampaignName,
            ["location"] = new JsonObject
            {
                ["area"] = overview.AreaId,
                ["name"] = overview.AreaName,
                ["x"] = overview.X,
                ["y"] = overview.Y,
                ["facing"] = overview.Facing,
                ["elapsedDays"] = overview.ElapsedDays,
                ["elapsedSteps"] = overview.ElapsedSteps,
                ["date"] = overview.FormattedDate,
                ["ended"] = overview.Ended,
            },
            ["history"] = new JsonArray((overview.History ?? []).Select(entry => (JsonNode)new JsonObject
            {
                ["gameMs"] = entry.GameMs,
                ["date"] = entry.Date,
                ["category"] = entry.Category,
                ["title"] = entry.Title,
                ["text"] = entry.Text,
            }).ToArray()),
            ["party"] = new JsonArray(overview.Party.Select(member => (JsonNode)new JsonObject
            {
                ["name"] = member.Name,
                ["class"] = member.ClassName,
                ["level"] = member.Level,
                ["tracks"] = Strings(member.Tracks),
                ["levelReady"] = member.LevelReady,
                ["conditions"] = Strings(member.Conditions),
            }).ToArray()),
            ["currencies"] = Strings(overview.Currencies),
            ["hud"] = new JsonArray(overview.Hud.Select(h => (JsonNode)new JsonObject
            {
                ["id"] = h.Id,
                ["label"] = h.Label,
                ["value"] = h.Value,
                ["slot"] = h.Slot,
            }).ToArray()),
            ["activeQuests"] = new JsonArray(overview.ActiveQuests.Select(entry => (JsonNode)BuildCodexEntry(entry)).ToArray()),
            ["completedQuests"] = new JsonArray(overview.CompletedQuests.Select(entry => (JsonNode)BuildCodexEntry(entry)).ToArray()),
            ["clues"] = new JsonArray(overview.Clues.Select(entry => (JsonNode)BuildCodexEntry(entry)).ToArray()),
        };
    }

    private static JsonObject? BuildContinuousMap(CampaignRunner runner, RuleSet rules, CampaignState state, List<JsonNode> mapActors)
    {
        if (ContinuousWorldDomain.Find(state.Domains) is not { Active: true } pose || pose.Area != state.Area)
        {
            return null;
        }

        const double RadarRadius = 45.0;
        Definition area = state.Area;
        ContinuousAreaConfig cfg = ContinuousAreaConfig.Read(area);
        double minX = cfg.BoundsMin.X;
        double minY = cfg.BoundsMin.Y;
        double maxX = cfg.BoundsMax.X;
        double maxY = cfg.BoundsMax.Y;

        AreaTerrain? terrain = area.Json.TryGetProperty("terrain", out _)
            ? AreaTerrain.Of(rules, runner, area)
            : null;
        if (terrain is not null)
        {
            minX = 0.0;
            minY = 0.0;
            maxX = terrain.Width;
            maxY = terrain.Height;
        }

        double? waterLevel = null;
        if (area.Json.TryGetProperty("fluid", out JsonElement fluidEl)
            && fluidEl.ValueKind == JsonValueKind.Object
            && fluidEl.TryGetProperty("level", out JsonElement lvlEl)
            && lvlEl.ValueKind == JsonValueKind.Number)
        {
            waterLevel = lvlEl.GetDouble();
        }
        else if (area.Json.TryGetProperty("continuous", out JsonElement contEl)
            && contEl.TryGetProperty("fluid", out JsonElement cFluidEl)
            && cFluidEl.ValueKind == JsonValueKind.Object
            && cFluidEl.TryGetProperty("level", out JsonElement cLvlEl)
            && cLvlEl.ValueKind == JsonValueKind.Number)
        {
            waterLevel = cLvlEl.GetDouble();
        }

        JsonArray landmarks = [];
        HashSet<string> seenLandmarks = new(StringComparer.Ordinal);
        void AddLandmark(string id, string name, string kind, double x, double y)
        {
            if (seenLandmarks.Add(id))
            {
                landmarks.Add((JsonNode)new JsonObject
                {
                    ["id"] = id,
                    ["name"] = name,
                    ["kind"] = kind,
                    ["x"] = Math.Round(x, 2),
                    ["y"] = Math.Round(y, 2),
                });
            }
        }

        if (area.Json.TryGetProperty("automap", out JsonElement automapEl)
            && automapEl.TryGetProperty("landmarks", out JsonElement lmList)
            && lmList.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement lm in lmList.EnumerateArray())
            {
                if (!lm.TryGetProperty("pos", out JsonElement posEl) || posEl.ValueKind != JsonValueKind.Array || posEl.GetArrayLength() < 2)
                {
                    continue;
                }

                string id = lm.TryGetProperty("id", out JsonElement idEl) && idEl.GetString() is string s ? s : $"lm_{landmarks.Count}";
                string name = lm.TryGetProperty("name", out JsonElement nameEl) && nameEl.GetString() is string n ? n : id;
                string kind = lm.TryGetProperty("kind", out JsonElement kindEl) && kindEl.GetString() is string k ? k : "landmark";
                AddLandmark(id, name, kind, posEl[0].GetDouble(), posEl[1].GetDouble());
            }
        }

        WorldInteractionState? interactionState = WorldInteractionDomain.Find(state.Domains);
        if (area.Json.TryGetProperty("interactables", out JsonElement intEl) && intEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in intEl.EnumerateArray())
            {
                if (!item.TryGetProperty("pos", out JsonElement posEl) || posEl.ValueKind != JsonValueKind.Array || posEl.GetArrayLength() < 2)
                {
                    continue;
                }

                string id = item.TryGetProperty("id", out JsonElement idEl) && idEl.GetString() is string s ? s : $"int_{landmarks.Count}";
                bool isSecret = item.TryGetProperty("secret", out JsonElement secEl) && secEl.ValueKind == JsonValueKind.True;
                if (isSecret && (interactionState is null || !interactionState.DiscoveredSecrets.Contains($"{area.QualifiedId}@{id}")))
                {
                    continue;
                }

                bool isLandmark = (item.TryGetProperty("automap_landmark", out JsonElement amFlag) && amFlag.ValueKind == JsonValueKind.True)
                    || (item.TryGetProperty("kind", out JsonElement kindEl) && kindEl.GetString() is "door" or "portal" or "exit" or "shrine" or "fountain" or "well" or "shop" or "tavern" or "temple" or "sign");
                if (!isLandmark)
                {
                    continue;
                }

                string name = item.TryGetProperty("name", out JsonElement nameEl) && nameEl.GetString() is string n ? n : id;
                string kind = item.TryGetProperty("kind", out JsonElement kEl) && kEl.GetString() is string k ? k : "interactable";
                AddLandmark(id, name, kind, posEl[0].GetDouble(), posEl[1].GetDouble());
            }
        }

        if (area.Json.TryGetProperty("continuous", out JsonElement contForTrig)
            && contForTrig.TryGetProperty("triggers", out JsonElement trigEl)
            && trigEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement trig in trigEl.EnumerateArray())
            {
                if (!trig.TryGetProperty("pos", out JsonElement posEl) || posEl.ValueKind != JsonValueKind.Array || posEl.GetArrayLength() < 2)
                {
                    continue;
                }

                string id = trig.TryGetProperty("id", out JsonElement idEl) && idEl.GetString() is string s ? s : $"trig_{landmarks.Count}";
                string name = trig.TryGetProperty("name", out JsonElement nameEl) && nameEl.GetString() is string n ? n : id;
                string kind = trig.TryGetProperty("kind", out JsonElement kEl) && kEl.GetString() is string k ? k : "portal";
                if (kind is "portal" or "exit" or "door" or "landmark")
                {
                    AddLandmark(id, name, kind, posEl[0].GetDouble(), posEl[1].GetDouble());
                }
            }
        }

        JsonArray actors = [];
        foreach (JsonNode node in mapActors)
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            double ax = ReadNumber(obj["worldX"]) ?? ReadNumber(obj["x"]) ?? 0.0;
            double ay = ReadNumber(obj["worldY"]) ?? ReadNumber(obj["y"]) ?? 0.0;
            actors.Add((JsonNode)new JsonObject
            {
                ["id"] = obj["id"]?.DeepClone(),
                ["name"] = obj["name"]?.DeepClone(),
                ["x"] = Math.Round(ax, 2),
                ["y"] = Math.Round(ay, 2),
                ["disposition"] = obj["disposition"]?.DeepClone(),
                ["hostile"] = obj["hostile"]?.DeepClone(),
                ["talkable"] = obj["talkable"]?.DeepClone(),
            });
        }

        JsonObject? terrainJson = null;
        if (terrain is not null)
        {
            JsonObject palette = new() { ["~"] = "#1c4a70" };
            for (int i = 0; i < Math.Min(terrain.Grounds.Count, 10); i++)
            {
                TerrainGround g = terrain.Grounds[i];
                palette[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = $"#{g.Red:x2}{g.Green:x2}{g.Blue:x2}";
            }

            static JsonArray SampleGrid(AreaTerrain t, double? waterLvl, double originX, double originY, double spanX, double spanY, int size)
            {
                JsonArray rows = [];
                for (int gy = 0; gy < size; gy++)
                {
                    char[] row = new char[size];
                    double wy = originY + (((gy + 0.5) / size) * spanY);
                    for (int gx = 0; gx < size; gx++)
                    {
                        double wx = originX + (((gx + 0.5) / size) * spanX);
                        if (wx < 0 || wy < 0 || wx > t.Width || wy > t.Height)
                        {
                            row[gx] = ' ';
                            continue;
                        }

                        double mx = wx * t.CellSize;
                        double mz = wy * t.CellSize;
                        if (waterLvl is double wl && (t.HeightAt(mx, mz) / t.CellSize) <= wl)
                        {
                            row[gx] = '~';
                            continue;
                        }

                        int idx = Math.Clamp(t.GroundIndexAt(mx, mz), 0, 9);
                        row[gx] = (char)('0' + idx);
                    }

                    rows.Add((JsonNode)new string(row));
                }

                return rows;
            }

            terrainJson = new JsonObject
            {
                ["gridSize"] = 25,
                ["rows"] = SampleGrid(terrain, waterLevel, pose.X - RadarRadius, pose.Y - RadarRadius, RadarRadius * 2.0, RadarRadius * 2.0, 25),
                ["overviewSize"] = 32,
                ["overviewRows"] = SampleGrid(terrain, waterLevel, 0.0, 0.0, terrain.Width, terrain.Height, 32),
                ["palette"] = palette,
            };
        }

        return new JsonObject
        {
            ["area"] = area.QualifiedId,
            ["name"] = area.Name,
            ["radius"] = RadarRadius,
            ["party"] = new JsonObject
            {
                ["x"] = Math.Round(pose.X, 2),
                ["y"] = Math.Round(pose.Y, 2),
                ["z"] = Math.Round(pose.Z, 2),
                ["yaw"] = Math.Round(pose.Yaw, 1),
            },
            ["bounds"] = new JsonObject
            {
                ["minX"] = Math.Round(minX, 2),
                ["minY"] = Math.Round(minY, 2),
                ["maxX"] = Math.Round(maxX, 2),
                ["maxY"] = Math.Round(maxY, 2),
            },
            ["landmarks"] = landmarks,
            ["actors"] = actors,
            ["terrain"] = terrainJson,
        };
    }

    private static double? ReadNumber(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue(out double d))
        {
            return d;
        }

        if (value.TryGetValue(out int i))
        {
            return i;
        }

        if (value.TryGetValue(out long l))
        {
            return l;
        }

        if (value.TryGetValue(out float f))
        {
            return f;
        }

        if (value.TryGetValue(out decimal m))
        {
            return (double)m;
        }

        if (value.TryGetValue(out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double parsed))
        {
            return parsed;
        }

        return null;
    }

    /// <summary>The controls of play with the player's keys, and what the player chose about looking round.</summary>
    private static JsonObject ControlsProjection(GameSession session) => new()
    {
        ["list"] = new JsonArray((session.Choices?.Keys.Now ?? []).Select(control => (JsonNode)new JsonObject
        {
            ["id"] = control.Id,
            ["keys"] = Strings(control.Keys),
            ["key"] = control.Key,
            ["holdInput"] = control.Hold,
            ["gridCommand"] = control.Grid,
            ["command"] = control.Command,
            ["isExtra"] = control.Extra,
            ["pageOwns"] = control.PageOwns,
        }).ToArray()),
        ["mouseSpeed"] = session.Choices?.Look.MouseSpeed ?? 1,
        ["mouseInverted"] = session.Choices?.Look.MouseInverted ?? false,
    };

    private static JsonObject HelpersProjection(GameSession session)
    {
        HelpersConfig cfg = session.Helpers.Config;
        return new JsonObject
        {
            ["mode"] = HelpersConfig.FormatMode(session.Helpers.Mode),
            ["enabled"] = session.Helpers.IsEnabled,
            ["running"] = session.Helpers.IsSidecarRunning,
            ["baseUrl"] = session.Helpers.ActiveBaseUrl,
            ["sir"] = new JsonObject
            {
                ["enabled"] = cfg.Sir.Enabled,
                ["model"] = cfg.Sir.Model,
                ["autoThreshold"] = cfg.Sir.AutoExecuteThreshold,
                ["confirmThreshold"] = cfg.Sir.ConfirmThreshold,
            },
            ["osiris"] = new JsonObject
            {
                ["enabled"] = cfg.Osiris.Enabled,
                ["model"] = cfg.Osiris.Model,
            },
            ["porter"] = new JsonObject
            {
                ["enabled"] = cfg.Porter.Enabled,
                ["model"] = cfg.Porter.Model,
            },
            ["pendingSuggestion"] = session.PendingSirSuggestion,
            ["pendingConfidence"] = session.PendingSirConfidence,
            ["error"] = session.Helpers.LastError,
        };
    }

    private static JsonArray BuildContinuousObjects(
        CampaignRunner runner,
        RuleSet playRules,
        CampaignState state,
        ContinuousPoseState activeContPose,
        bool isDark,
        Func<AreaLighting> getLighting,
        Func<AreaMapVisibility> getMapVisibility)
    {
        if (isDark)
        {
            return [];
        }

        JsonArray combined = [];
        var rawObjects = runner.AreaObjects.VisibleObjects();
        if (rawObjects.Count > 0)
        {
            bool hasGridMap = state.Area.Json.TryGetProperty("map", out _) || playRules.AreaTilemaps.ContainsKey(state.Area);
            AreaLighting? worldLighting = null;
            AreaMapVisibility? worldVis = null;
            foreach (ActiveAreaObject obj in rawObjects)
            {
                if (hasGridMap)
                {
                    worldLighting ??= getLighting();
                    worldVis ??= getMapVisibility();
                    if (!runner.Lighting.IsCellVisible(obj.X, obj.Y, worldLighting) || !worldVis.IsVisible(obj.X, obj.Y))
                    {
                        continue;
                    }
                }

                string objKey = StimulusEngine.ObjectKey(state.Area.QualifiedId, obj.Id);
                state.Features.ObjectStates.TryGetValue(objKey, out WorldObjectState? os);
                BoardObject? boardMeta = runner.Board.Find(state.Area, obj.Id);
                ContinuousObjectMeasurement? measured = WorldInteraction.MeasureContinuousObject(runner, obj.Id);
                double distance = measured is not null
                    ? Math.Round(measured.Distance, 3)
                    : Math.Round(Math.Sqrt(Math.Pow((obj.X + 0.5) - activeContPose.X, 2) + Math.Pow((obj.Y + 0.5) - activeContPose.Y, 2)), 3);
                string? bearing = measured?.Bearing ?? (Math.Abs(obj.X - state.X) + Math.Abs(obj.Y - state.Y) > 0
                    ? Facings.Name(runner.Grid.PrimaryDirectionTo(obj.X, obj.Y))
                    : null);
                JsonObject objNode = new()
                {
                    ["id"] = obj.Id,
                    ["name"] = obj.Name,
                    ["kind"] = boardMeta?.Kind ?? obj.Id,
                    ["source"] = "object",
                    ["x"] = obj.X,
                    ["y"] = obj.Y,
                    ["width"] = boardMeta?.Width ?? 1,
                    ["height"] = boardMeta?.Height ?? 1,
                    ["dynamic"] = boardMeta?.Dynamic ?? false,
                    ["attached"] = boardMeta?.Attached ?? false,
                    ["distance"] = distance,
                    ["adjacent"] = measured is not null ? (measured.InReach && measured.InSight) : obj.InReach,
                    ["direction"] = obj.Direction is Facing d ? Facings.Name(d) : null,
                    ["bearing"] = bearing,
                    ["verbs"] = new JsonArray(obj.Verbs.Select(v => (JsonNode)new JsonObject
                    {
                        ["verb"] = v.Verb,
                        ["label"] = v.Label,
                        ["command"] = v.Command,
                        ["available"] = v.Available,
                        ["hint"] = v.Hint,
                    }).ToArray()),
                };
                if (measured is not null)
                {
                    objNode["place"] = measured.Place;
                    objNode["pos"] = new JsonArray(Math.Round(measured.X, 3), Math.Round(measured.Y, 3), Math.Round(measured.Z, 3));
                    objNode["reach"] = measured.Reach;
                    objNode["in_reach"] = measured.InReach;
                    objNode["in_sight"] = measured.InSight;
                    objNode["tags"] = Strings(measured.Tags);
                }

                JsonArray objConditions = BuildConditionsArray(os?.ActiveConditions.Entries);
                if (objConditions.Count > 0)
                {
                    objNode["conditions"] = objConditions;
                }

                if (BuildObjectStateJson(os) is JsonObject stateObj)
                {
                    objNode["state"] = stateObj;
                }

                combined.Add((JsonNode)objNode);
            }
        }

        foreach (ActiveInteractableInfo item in WorldInteraction.ActiveInteractables(runner))
        {
            JsonObject node = new()
            {
                ["id"] = item.Id,
                ["name"] = item.Name,
                ["kind"] = item.Kind,
                ["source"] = "interactable",
                ["place"] = item.Place,
                ["pos"] = new JsonArray(Math.Round(item.X, 3), Math.Round(item.Y, 3), Math.Round(item.Z, 3)),
                ["x"] = (int)Math.Floor(item.X),
                ["y"] = (int)Math.Floor(item.Y),
                ["label"] = item.Label,
                ["distance"] = Math.Round(item.Distance, 3),
                ["reach"] = item.Reach,
                ["in_reach"] = item.InReach,
                ["in_sight"] = item.InSight,
                ["adjacent"] = item.InReach && item.InSight,
                ["bearing"] = item.Bearing,
                ["locked"] = item.Locked,
                ["trapped"] = item.Trapped,
                ["opened"] = item.Opened,
                ["tags"] = Strings(item.Tags),
                ["conditions"] = BuildConditionsArray(item.Conditions),
            };
            if (!string.IsNullOrWhiteSpace(item.Description))
            {
                node["description"] = item.Description;
            }

            if (BuildObjectStateJson(item.StateValues, item.Lit, item.TransformedTo) is JsonObject stObj)
            {
                node["state"] = stObj;
            }

            if (!string.IsNullOrWhiteSpace(item.Material))
            {
                node["material"] = item.Material;
            }

            if (item.Sealed is bool sealedFlag)
            {
                node["sealed"] = sealedFlag;
            }

            if (item.Contents.Count > 0 && item.Sealed != true)
            {
                node["contents"] = Strings(item.Contents);
            }

            if (!item.Prompt)
            {
                node["prompt"] = false;
            }

            if (item.AutoCollect)
            {
                node["auto_collect"] = true;
            }

            combined.Add((JsonNode)node);
        }

        return combined;
    }

    private static JsonArray BuildConditionsArray(IEnumerable<RustyTales.Core.Conditions.ActiveCondition>? entries)
    {
        JsonArray arr = [];
        if (entries is null)
        {
            return arr;
        }

        foreach (RustyTales.Core.Conditions.ActiveCondition ac in entries)
        {
            JsonObject condObj = new()
            {
                ["id"] = ac.Condition.QualifiedId,
                ["name"] = ac.Condition.Name,
                ["slot"] = ac.Slot,
            };
            if (ac.Values.Count > 0)
            {
                JsonObject vals = new();
                foreach ((string k, decimal v) in ac.Values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    vals[k] = v;
                }

                condObj["values"] = vals;
            }

            arr.Add((JsonNode)condObj);
        }

        return arr;
    }

    private static JsonObject? BuildObjectStateJson(WorldObjectState? os) =>
        os is null ? null : BuildObjectStateJson(os.Values, os.Lit, os.TransformedTo);

    private static JsonObject? BuildObjectStateJson(
        IReadOnlyDictionary<string, string> values,
        bool? lit,
        string? transformedTo)
    {
        if (values.Count == 0 && !lit.HasValue && string.IsNullOrWhiteSpace(transformedTo))
        {
            return null;
        }

        JsonObject st = new();
        if (lit is bool litFlag)
        {
            st["lit"] = litFlag;
        }

        if (!string.IsNullOrWhiteSpace(transformedTo))
        {
            st["transformed_to"] = transformedTo;
        }

        foreach ((string k, string v) in values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            st[k] = v;
        }

        return st;
    }

    private static string Number(decimal? value) => value?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "-";
}
