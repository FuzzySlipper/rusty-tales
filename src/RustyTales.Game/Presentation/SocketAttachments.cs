using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation;

/// <summary>Shared services passed from <c>SceneView</c> so attachments can load sprites, static GLB meshes, and enchantment FX.</summary>
public sealed record AttachmentHost(
    IEngineContext Engine,
    IModuleReader Library,
    EnvironmentalFx FxTextures,
    Func<ModuleSet, Definition, RenderResource?> TextureFor);

/// <summary>
/// Manages decoupled socket-mounted equipment attachments (weapons, shields,
/// torches, staves, and optional looping enchantment FX) for one character
/// figure in <see cref="Paperdoll"/>, <see cref="CombatScene"/>, or the
/// overhead party token in <c>SceneView</c>.
/// </summary>
public sealed class SocketAttachments : IDisposable
{
    private readonly AttachmentHost _host;
    private readonly IdBlock _objectIds;
    private readonly IdBlock _emitterIds;
    private readonly IdBlock _lightIds;
    private readonly List<Mounted> _mounted = [];
    private readonly List<IDisposable> _retired = [];
    private string _signature = string.Empty;
    private double _elapsedSeconds;

    public SocketAttachments(AttachmentHost host, SceneIds ids)
    {
        _host = host;
        // One figure's mounted items and their enchantment fx, renumbered from the start whenever the figure's equipment changes.
        _objectIds = ids.Objects.Reserve(16);
        _emitterIds = ids.Emitters.Reserve(16);
        _lightIds = ids.Lights.Reserve(8);
    }

    public int Count => _mounted.Count;

    /// <summary>Synchronizes mounted attachments with <paramref name="equipped"/>, retiring replaced resources cleanly.</summary>
    public void Sync(RuleSet? rules, ModuleSet? set, IReadOnlyList<EquippedAttachment>? equipped)
    {
        IReadOnlyList<EquippedAttachment> list = equipped ?? [];
        string nextSig = BuildSignature(list);
        if (nextSig == _signature)
        {
            return;
        }

        Clear();
        _signature = nextSig;
        if (rules is null || set is null || list.Count == 0)
        {
            return;
        }

        ulong objId = _objectIds.First;
        ulong emitterId = _emitterIds.First;
        ulong lightId = _lightIds.First;
        foreach (EquippedAttachment item in list)
        {
            if (BuildMounted(rules, set, item, ref objId, ref emitterId, ref lightId) is Mounted built)
            {
                _mounted.Add(built);
            }
        }

        _objectIds.CheckUsedTo(objId);
        _emitterIds.CheckUsedTo(emitterId);
        _lightIds.CheckUsedTo(lightId);
    }

    /// <summary>Last world-space FX anchors updated per socket, for presentation tests (#12001).</summary>
    internal IReadOnlyDictionary<string, Vector3> LastFxWorldAnchors => _lastFxWorldAnchors;
    private readonly Dictionary<string, Vector3> _lastFxWorldAnchors = new(StringComparer.Ordinal);

    /// <summary>
    /// Emits appearance facts for every mounted attachment on <paramref name="host"/>:
    /// riding the joint of a socket the figure has (a VDTM bone, a rigged model's
    /// joint, offset by the socket's grip), else placed beside a flat figure.
    /// When emitting on <see cref="RenderLayer.Viewmodel"/>, pass <paramref name="worldFrame"/>
    /// (the live camera world transform) so world-space lights and particle emitters follow the
    /// camera while held meshes and FX sprites stay locked in camera-local viewmodel space (#12001).
    /// </summary>
    public void EmitFacts(IFigure host, bool faceRight, bool visible, SceneFacts facts, Transform? worldFrame = null)
    {
        if (host is VdtmFigureView vdtm)
        {
            ApplyVdtmHandPoses(vdtm.Live);
        }

        if (_mounted.Count == 0)
        {
            return;
        }

        Transform hostPlacement = host.Placement;
        Transform worldHostPlacement = worldFrame is Transform wf ? FigurePose.Compose(wf, hostPlacement) : hostPlacement;
        JointPoses poses = new(_host.Engine.Animation);
        foreach (Mounted m in _mounted)
        {
            m.Paint(_host.Engine.Graphics, host.Palette);
            Vector3 fxWorldAnchor;
            Vector3 fxSpriteAnchor;
            FigureSocket? boundSocket = null;
            Transform boundLocal = default;
            if (host.Socket(m.Socket) is FigureSocket socket)
            {
                Transform local = OnGrip(socket.Grip, new Transform(m.Offset, EulerDegreesToQuaternion(m.RotationDeg), new Vector3(m.Scale)));
                if (m.Visual is Appearance visual)
                {
                    facts.Appearances.Add(new AppearanceFact(m.ObjectId, true, socket.ParentObjectId, local, visual, visible, facts.Layer));
                    facts.JointAttachments.Add(new MeshJointAttachment(m.ObjectId, socket.Joint));
                }

                boundSocket = socket;
                boundLocal = local;
                fxSpriteAnchor = FxAnchorOn(socket, poses, hostPlacement, local, m.FxOffset);
                fxWorldAnchor = worldFrame is not null
                    ? FxAnchorOn(socket, poses, worldHostPlacement, local, m.FxOffset)
                    : fxSpriteAnchor;
            }
            else
            {
                float dir = faceRight ? 1f : -1f;
                Vector3 anchorLocal = SpriteSocketAnchor(m.Socket, host.Height, faceRight);
                Vector3 offsetLocal = new(m.Offset.X * dir, m.Offset.Y, m.Offset.Z);
                Vector3 layerPos = hostPlacement.Translation + Vector3.Transform(anchorLocal + offsetLocal, hostPlacement.Rotation);
                Vector3 rotDeg = faceRight ? m.RotationDeg : new Vector3(m.RotationDeg.X, -m.RotationDeg.Y, -m.RotationDeg.Z);
                Quaternion layerRot = hostPlacement.Rotation * EulerDegreesToQuaternion(rotDeg);
                Vector3 worldScale = m.IsSprite
                    ? new Vector3(m.Scale * dir, m.Scale, m.Scale)
                    : new Vector3(m.Scale, m.Scale, m.Scale);

                if (m.Visual is Appearance visual)
                {
                    facts.Appearances.Add(new AppearanceFact(m.ObjectId, false, 0, new Transform(layerPos, layerRot, worldScale), visual, visible, facts.Layer));
                }

                Vector3 fxDelta = new(m.FxOffset.X * dir, m.FxOffset.Y, m.FxOffset.Z);
                fxSpriteAnchor = layerPos + Vector3.Transform(fxDelta * m.Scale, layerRot);
                if (worldFrame is not null)
                {
                    Vector3 worldPos = worldHostPlacement.Translation + Vector3.Transform(anchorLocal + offsetLocal, worldHostPlacement.Rotation);
                    Quaternion worldRot = worldHostPlacement.Rotation * EulerDegreesToQuaternion(rotDeg);
                    fxWorldAnchor = worldPos + Vector3.Transform(fxDelta * m.Scale, worldRot);
                }
                else
                {
                    fxWorldAnchor = fxSpriteAnchor;
                }
            }

            _lastFxWorldAnchors[m.Socket] = fxWorldAnchor;
            m.UpdateFx(_host.Engine, fxWorldAnchor, fxSpriteAnchor, visible, _elapsedSeconds, facts, boundSocket, boundLocal);
        }
    }

    /// <summary>Advances animated attachment sprites, flickering enchantment lights, and fx riding a figure's joints.</summary>
    public bool Tick(PlaybackFrames frames, double deltaSeconds, IFigure? host = null, bool visible = true, Transform? worldFrame = null)
    {
        _elapsedSeconds += deltaSeconds;
        bool changed = false;
        JointPoses poses = new(_host.Engine.Animation);
        Transform? worldHostPlacement = host is not null
            ? (worldFrame is Transform wf ? FigurePose.Compose(wf, host.Placement) : host.Placement)
            : null;
        foreach (Mounted m in _mounted)
        {
            if (m.Playback is SpritePlayback playback)
            {
                changed |= frames.Advance(playback);
            }

            if (host is not null && worldHostPlacement is Transform whp && host.Socket(m.Socket) is FigureSocket socket)
            {
                Transform local = OnGrip(socket.Grip, new Transform(m.Offset, EulerDegreesToQuaternion(m.RotationDeg), new Vector3(m.Scale)));
                Vector3 worldAnchor = FxAnchorOn(socket, poses, whp, local, m.FxOffset);
                _lastFxWorldAnchors[m.Socket] = worldAnchor;
                m.UpdateFxAnchorOnly(_host.Engine, worldAnchor, visible, _elapsedSeconds);
            }

            changed |= m.TickFx(_host.Engine, frames, _elapsedSeconds);
        }

        return changed;
    }

    /// <summary>Clears active attachments, retiring graphics handles for reverse-order disposal after publish.</summary>
    public void Clear()
    {
        foreach (Mounted m in _mounted)
        {
            m.Retire(_retired);
        }

        _mounted.Clear();
        _signature = string.Empty;
    }

    /// <summary>Disposes retired graphics handles in reverse creation order once no published snapshot references them.</summary>
    public void ReleaseRetired()
    {
        for (int index = _retired.Count - 1; index >= 0; index--)
        {
            if (_retired[index] is SpritePlayback)
            {
                _retired[index].Dispose();
            }
        }

        for (int index = _retired.Count - 1; index >= 0; index--)
        {
            if (_retired[index] is not SpritePlayback)
            {
                _retired[index].Dispose();
            }
        }

        _retired.Clear();
    }

    public void Dispose()
    {
        Clear();
        ReleaseRetired();
    }

    private void ApplyVdtmHandPoses(VdtmFigure vdtm)
    {
        VdtmHandPose right = VdtmHandPose.BakedOpen;
        VdtmHandPose left = VdtmHandPose.BakedOpen;
        foreach (Mounted m in _mounted)
        {
            VdtmHandPose resolved = m.HandPose switch
            {
                "fist" => VdtmHandPose.Fist,
                "open" => VdtmHandPose.SculptedOpen,
                "hidden" => VdtmHandPose.Hidden,
                _ => VdtmHandPose.Fist,
            };
            string s = m.Socket.ToLowerInvariant();
            if (s is "hand_r" or "weapon_r")
            {
                right = resolved;
            }
            else if (s is "hand_l" or "weapon_l" or "offhand")
            {
                left = resolved;
            }
        }

        vdtm.SetHands(right, left);
    }

    private Mounted? BuildMounted(
        RuleSet rules,
        ModuleSet set,
        EquippedAttachment equipped,
        ref ulong nextObjectId,
        ref ulong nextEmitterId,
        ref ulong nextLightId)
    {
        Definition att = equipped.Attachment;
        JsonElement json = att.Json;
        Vector3 offset = EnvironmentalFx.OptionalVec3(json, "offset", Vector3.Zero);
        Vector3 rotationDeg = EnvironmentalFx.OptionalVec3(json, "rotation", Vector3.Zero);
        float scale = EnvironmentalFx.OptionalFloat(json, "scale", 1f);
        Vector3 fxOffset = EnvironmentalFx.OptionalVec3(json, "fx_offset", new Vector3(0f, 0.18f, 0f));
        string handPose = json.TryGetProperty("hand_pose", out JsonElement hp) ? hp.GetString()! : "auto";
        Color tint = EnvironmentalFx.ParseColor(json, "tint", new Color(1f, 1f, 1f, 1f));

        ulong objectId = nextObjectId++;
        List<IDisposable> graphicsHandles = [];
        Appearance? visual = null;
        SpritePlayback? playback = null;
        bool isSprite = false;
        List<GlbMaterialSlot>? paintable = null;

        if (json.TryGetProperty("sprite", out _))
        {
            isSprite = true;
            if (rules.TryReference(att, "$.sprite") is Definition spriteAsset
                && _host.TextureFor(set, spriteAsset) is RenderResource tex
                && rules.ImageSizes.TryGetValue(spriteAsset, out (int Width, int Height) imgSize))
            {
                float height = EnvironmentalFx.OptionalFloat(json, "height", 0.45f);
                Vector2 pivot = json.TryGetProperty("pivot", out JsonElement piv)
                    ? new Vector2((float)piv[0].GetDouble(), (float)piv[1].GetDouble())
                    : new Vector2(0.5f, 0.25f);
                bool isSheet = Media.MediaOf(spriteAsset) == "sheet";
                int fw = isSheet ? spriteAsset.Json.GetProperty("frame_size")[0].GetInt32() : imgSize.Width;
                int fh = isSheet ? spriteAsset.Json.GetProperty("frame_size")[1].GetInt32() : imgSize.Height;
                Vector2 worldSize = new(height * fw / Math.Max(1, fh), height);
                int cols = Math.Max(1, imgSize.Width / Math.Max(1, fw));
                int rows = Math.Max(1, imgSize.Height / Math.Max(1, fh));
                int count = isSheet
                    ? (spriteAsset.Json.TryGetProperty("frame_count", out JsonElement fc) ? fc.GetInt32() : cols * rows)
                    : 1;

                SpriteAtlasFrame[] atlasFrames = new SpriteAtlasFrame[count];
                for (int i = 0; i < count; i++)
                {
                    int x = (i % cols) * fw;
                    int y = (i / cols) * fh;
                    atlasFrames[i] = TextureSampling.Frame(spriteAsset, (uint)i, x, y, fw, fh, imgSize, worldSize);
                }

                SpriteAtlas atlas = _host.Engine.Graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(tex, atlasFrames));
                graphicsHandles.Add(atlas);
                SpriteMaterialDescriptor mat = new(
                    SpriteLightingMode.Unlit,
                    default,
                    default,
                    0f,
                    0f,
                    SpriteAlphaMode.Blend,
                    0f,
                    SpriteShadowPolicy.None,
                    SpriteBlendMode.Alpha,
                    0f,
                    default,
                    Vector3.Zero,
                    0f,
                    default,
                    0f,
                    false);
                visual = _host.Engine.Graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
                    atlas,
                    0,
                    pivot,
                    Vector2.One,
                    BillboardMode.None,
                    SpriteSizeMode.World,
                    15,
                    SpriteDepthPolicy.Default,
                    tint,
                    mat));
                graphicsHandles.Add(visual);

                if (isSheet && spriteAsset.Json.TryGetProperty("animations", out JsonElement anims))
                {
                    using JsonElement.ObjectEnumerator enumerator = anims.EnumerateObject();
                    if (enumerator.MoveNext())
                    {
                        JsonElement animEl = enumerator.Current.Value;
                        double seconds = 1.0 / Math.Max(0.1, animEl.GetProperty("fps").GetDouble());
                        bool loop = !animEl.TryGetProperty("loop", out JsonElement lEl) || lEl.GetBoolean();
                        SpritePlaybackFrame[] played = animEl.GetProperty("frames").EnumerateArray()
                            .Select(idx => new SpritePlaybackFrame((uint)idx.GetInt32(), seconds))
                            .ToArray();
                        if (played.Length > 0)
                        {
                            playback = _host.Engine.Graphics.CreateSpritePlayback(new SpritePlaybackCreateRequest(
                                visual,
                                atlas,
                                played,
                                ReadOnlyMemory<SpritePlaybackMarker>.Empty,
                                loop ? SpritePlaybackLoopMode.Loop : SpritePlaybackLoopMode.OneShot,
                                1));
                            _host.Engine.Graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(playback, SpritePlaybackControl.Start));
                            graphicsHandles.Add(playback);
                        }
                    }
                }
            }
        }
        else if (json.TryGetProperty("mesh", out JsonElement meshEl))
        {
            // A mesh takes the wearer's palette on its named materials unless it keeps its own colours.
            paintable = json.TryGetProperty("keep_colors", out JsonElement keep) && keep.GetBoolean() ? null : [];
            visual = LoadStaticMesh(set, att.Module, meshEl.GetString()!, tint, graphicsHandles, paintable);
        }
        else if (json.TryGetProperty("vdtm", out JsonElement vdtmEl))
        {
            visual = LoadVdtmSubMesh(set, att.Module, vdtmEl.GetString()!, tint, graphicsHandles);
        }

        Definition? fxDef = equipped.FxOverride ?? rules.TryReference(att, "$.fx");
        List<FxEmitter> fxEmitters = [];
        List<FxLight> fxLights = [];
        List<FxSprite> fxSprites = [];
        if (fxDef is not null)
        {
            BuildFxOverlay(rules, set, fxDef, fxEmitters, fxLights, fxSprites, graphicsHandles, ref nextObjectId, ref nextEmitterId, ref nextLightId);
        }

        return new Mounted(
            equipped.Socket,
            objectId,
            visual,
            playback,
            isSprite,
            offset,
            rotationDeg,
            scale,
            fxOffset,
            handPose,
            graphicsHandles,
            fxEmitters,
            fxLights,
            fxSprites)
        {
            Slots = paintable is { Count: > 0 } ? paintable : [],
        };
    }

    private Appearance? LoadStaticMesh(ModuleSet set, string moduleId, string file, Color tint, List<IDisposable> graphicsHandles, List<GlbMaterialSlot>? slots)
    {
        ModuleSource source = set.LoadOrder.First(loaded => loaded.Manifest.Id == moduleId).Manifest.Source;
        byte[]? bytes = _host.Library.ReadModule(source.Location, bundle => bundle.ReadBytes(file).ToArray());
        return bytes is null ? null : LoadGlbStaticMesh(_host.Engine.Graphics, _host.Engine.Content, bytes, tint, graphicsHandles, materialOverride: null, slots);
    }

    internal static Appearance? LoadGlbStaticMesh(IGraphicsService graphics, byte[] bytes, Color tint, List<IDisposable> graphicsHandles) =>
        LoadGlbStaticMesh(graphics, content: null, bytes, tint, graphicsHandles, materialOverride: null);

    internal static Appearance? LoadGlbStaticMesh(
        IEngineContext engine,
        byte[] bytes,
        Color tint,
        List<IDisposable> graphicsHandles,
        Func<string?, (Material Material, bool HasNormalMap)?>? materialOverride = null) =>
        LoadGlbStaticMesh(engine.Graphics, engine.Content, bytes, tint, graphicsHandles, materialOverride);

    internal static Appearance? LoadGlbStaticMesh(
        IGraphicsService graphics,
        IContentService? content,
        byte[] bytes,
        Color tint,
        List<IDisposable> graphicsHandles,
        Func<string?, (Material Material, bool HasNormalMap)?>? materialOverride = null,
        List<GlbMaterialSlot>? slots = null)
    {
        GlbMesh? decoded = GlbMesh.Read(bytes, out _);
        if (decoded is null || decoded.Primitives.Count == 0)
        {
            return null;
        }

        IReadOnlyList<GlbImage> images = decoded.Images ?? [];
        IReadOnlyList<GlbTexture> textures = decoded.Textures ?? [];
        Dictionary<(int TexIdx, TextureColorSpace Space), RenderResource?> loadedTextures = [];

        RenderResource? OpenEmbeddedTexture(int? texIdx, TextureColorSpace colorSpace)
        {
            if (texIdx is not int idx || content is null || idx < 0 || idx >= textures.Count)
            {
                return null;
            }

            (int, TextureColorSpace) key = (idx, colorSpace);
            if (loadedTextures.TryGetValue(key, out RenderResource? cached))
            {
                return cached;
            }

            GlbTexture tex = textures[idx];
            if (tex.ImageIndex < 0 || tex.ImageIndex >= images.Count)
            {
                loadedTextures[key] = null;
                return null;
            }

            GlbImage img = images[tex.ImageIndex];
            if (img.Bytes.Length == 0)
            {
                loadedTextures[key] = null;
                return null;
            }

            string ext = img.MimeType.ToLowerInvariant() switch
            {
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/webp" => ".webp",
                _ => ".png",
            };
            string virtualPath = $"glb-embedded-{idx}-{(colorSpace == TextureColorSpace.Linear ? "lin" : "srgb")}{ext}";
            using ContentReference contentRef = content.AdmitReference(new ContentAdmissionRequest(virtualPath, img.Bytes, Array.Empty<ContentSourceFile>()));
            RenderResource resource = graphics.OpenResourceFromContent(new RenderResourceContentRequest(contentRef, tex.Filter, tex.Wrap, colorSpace)).Handle;
            graphicsHandles.Add(resource);
            loadedTextures[key] = resource;
            return resource;
        }

        List<Vector3> positions = [];
        List<Vector3> normals = [];
        List<Vector2> uvs = [];
        List<Color> colors = [];
        List<Vector4> tangents = [];
        List<uint> indices = [];
        List<MeshGroup> groups = [];
        List<MeshMaterialBinding> bindings = [];
        Dictionary<GlbMaterialInfo, (ushort Slot, bool HasNormalMap)> materialSlotByInfo = [];
        ushort nextSlot = 0;
        bool anyTangents = false;

        foreach (GlbPrimitive prim in decoded.Primitives)
        {
            if (prim.Positions.Length == 0 || prim.Indices.Length < 3)
            {
                continue;
            }

            GlbMaterialInfo matInfo = prim.Material;
            if (!materialSlotByInfo.TryGetValue(matInfo, out (ushort Slot, bool HasNormalMap) slotInfo))
            {
                ushort slot = nextSlot++;
                Material material;
                bool hasNormal;
                if (materialOverride?.Invoke(matInfo.Name) is (Material overridden, bool overrideNormal))
                {
                    material = overridden;
                    hasNormal = overrideNormal;
                }
                else
                {
                    RenderResource? albedoTex = OpenEmbeddedTexture(matInfo.BaseColorTextureIndex, TextureColorSpace.Srgb);
                    RenderResource? normalTex = OpenEmbeddedTexture(matInfo.NormalTextureIndex, TextureColorSpace.Linear);
                    hasNormal = normalTex is not null;

                    Color factor = new(
                        matInfo.BaseColor.X * tint.R,
                        matInfo.BaseColor.Y * tint.G,
                        matInfo.BaseColor.Z * tint.B,
                        matInfo.BaseColor.W * tint.A);
                    Color baseColor = albedoTex is not null ? new Color(1f, 1f, 1f, 1f) : factor;
                    Color matTint = albedoTex is not null ? factor : new Color(1f, 1f, 1f, 1f);
                    float emissionIntensity = matInfo.Emissive == Vector3.Zero ? 0f : 1f;
                    MaterialAlphaMode alphaMode = matInfo.AlphaMode switch
                    {
                        "mask" => MaterialAlphaMode.Mask,
                        "blend" => MaterialAlphaMode.Blend,
                        _ => MaterialAlphaMode.Opaque,
                    };

                    material = graphics.CreateMaterial(new MaterialRequest(
                        baseColor,
                        albedoTex is not null ? new RenderResourceReference(albedoTex) : default,
                        Math.Clamp(matInfo.Roughness, 0f, 1f),
                        matTint,
                        matInfo.Emissive,
                        emissionIntensity,
                        matInfo.DoubleSided,
                        alphaMode,
                        Math.Clamp(matInfo.AlphaCutoff, 0f, 1f),
                        Math.Clamp(matInfo.Metalness, 0f, 1f),
                        normalTex is not null ? new RenderResourceReference(normalTex) : default,
                        Math.Max(0f, matInfo.NormalScale)));
                    graphicsHandles.Add(material);
                    slots?.Add(new GlbMaterialSlot(slot, matInfo.Name ?? "", matInfo.BaseColor.W * tint.A, matInfo.Emissive == Vector3.Zero ? null : 1f));
                }

                slotInfo = (slot, hasNormal);
                materialSlotByInfo[matInfo] = slotInfo;
                bindings.Add(new MeshMaterialBinding(slot, material));
            }

            uint baseVertex = (uint)positions.Count;
            Vector4[]? primTangents = prim.Tangents;
            if (primTangents is null && slotInfo.HasNormalMap)
            {
                primTangents = GlbMesh.ComputeTangents(prim.Positions, prim.Normals, prim.Uvs, prim.Indices);
            }

            if (primTangents is not null)
            {
                anyTangents = true;
            }

            for (int i = 0; i < prim.Positions.Length; i++)
            {
                positions.Add(prim.Positions[i]);
                normals.Add(i < prim.Normals.Length ? prim.Normals[i] : Vector3.UnitY);
                uvs.Add(i < prim.Uvs.Length ? prim.Uvs[i] : Vector2.Zero);
                Vector4 vc = i < prim.Colors.Length ? prim.Colors[i] : Vector4.One;
                colors.Add(new Color(vc.X, vc.Y, vc.Z, vc.W));
                tangents.Add(primTangents is not null && i < primTangents.Length ? primTangents[i] : new Vector4(1f, 0f, 0f, 1f));
            }

            uint firstIndex = (uint)indices.Count;
            foreach (uint idx in prim.Indices)
            {
                indices.Add(baseVertex + idx);
            }

            uint indexCount = (uint)indices.Count - firstIndex;
            if (indexCount >= 3)
            {
                groups.Add(new MeshGroup(slotInfo.Slot, firstIndex, indexCount));
            }
        }

        if (positions.Count == 0 || indices.Count < 3 || groups.Count == 0)
        {
            return null;
        }

        MeshResourceCreateRequest meshReq = anyTangents
            ? new MeshResourceCreateRequest(
                positions.ToArray(),
                normals.ToArray(),
                uvs.ToArray(),
                colors.ToArray(),
                indices.ToArray(),
                groups.ToArray(),
                bindings.ToArray(),
                tangents.ToArray())
            : new MeshResourceCreateRequest(
                positions.ToArray(),
                normals.ToArray(),
                uvs.ToArray(),
                colors.ToArray(),
                indices.ToArray(),
                groups.ToArray(),
                bindings.ToArray());

        MeshResource mesh = graphics.CreateMeshResource(meshReq);
        graphicsHandles.Add(mesh);
        Appearance appearance = graphics.CreateMeshAppearance(mesh);
        graphicsHandles.Add(appearance);
        return appearance;
    }

    private Appearance? LoadVdtmSubMesh(ModuleSet set, string moduleId, string vdtmPath, Color tint, List<IDisposable> graphicsHandles)
    {
        ModuleSource source = set.LoadOrder.First(loaded => loaded.Manifest.Id == moduleId).Manifest.Source;
        byte[]? bytes = _host.Library.ReadModule(source.Location, bundle => bundle.ReadBytes(vdtmPath).ToArray());
        if (bytes is null)
        {
            return null;
        }
        using JsonDocument doc = JsonDocument.Parse(bytes);
        if (!doc.RootElement.TryGetProperty("mesh", out JsonElement meshEl) || meshEl.GetString() is not string rel)
        {
            return null;
        }

        int slash = vdtmPath.LastIndexOf('/');
        string dir = slash >= 0 ? vdtmPath[..(slash + 1)] : "";
        string glbPath = rel.Contains('/', StringComparison.Ordinal) || dir.Length == 0 ? rel : dir + rel;
        return LoadStaticMesh(set, moduleId, glbPath, tint, graphicsHandles, slots: null);
    }

    private void BuildFxOverlay(
        RuleSet rules,
        ModuleSet set,
        Definition fxDef,
        List<FxEmitter> emitters,
        List<FxLight> lights,
        List<FxSprite> sprites,
        List<IDisposable> graphicsHandles,
        ref ulong nextObjectId,
        ref ulong nextEmitterId,
        ref ulong nextLightId)
    {
        JsonElement json = fxDef.Json;
        if (json.TryGetProperty("particles", out JsonElement particleList))
        {
            int pIdx = 0;
            foreach (JsonElement p in particleList.EnumerateArray())
            {
                string pPath = $"$.particles[{pIdx++}]";
                PresentationParticleVisual vis = p.TryGetProperty("visual", out JsonElement v) && v.GetString() == "cube"
                    ? PresentationParticleVisual.Cube
                    : PresentationParticleVisual.Billboard;
                RenderResourceReference spriteRef = default;
                ushort frameCount = (ushort)Math.Clamp(EnvironmentalFx.OptionalInt(p, "frame_count", 1), 1, ushort.MaxValue);
                if (vis == PresentationParticleVisual.Billboard)
                {
                    if (p.TryGetProperty("sprite", out _) && rules.TryReference(fxDef, $"{pPath}.sprite") is Definition spriteAsset
                        && _host.TextureFor(set, spriteAsset) is RenderResource customTex)
                    {
                        spriteRef = customTex;
                    }
                    else
                    {
                        bool nearest = p.TryGetProperty("sampling", out JsonElement sm) && sm.GetString() == "nearest";
                        spriteRef = nearest ? _host.FxTextures.GetPixelSquareTexture() : _host.FxTextures.GetSoftDotTexture();
                    }
                }

                bool burstMode = p.TryGetProperty("mode", out JsonElement modeEl) && modeEl.GetString() == "burst";
                float rate = EnvironmentalFx.OptionalFloat(p, "rate", burstMode ? 0f : 12f);
                uint burst = (uint)Math.Max(0, EnvironmentalFx.OptionalInt(p, "burst", burstMode ? 12 : 0));
                uint maxParticles = (uint)Math.Clamp(EnvironmentalFx.OptionalInt(p, "max_particles", 24), 1, 1024);
                (float lifeMin, float lifeMax) = p.TryGetProperty("lifetime", out JsonElement life)
                    ? ((float)life[0].GetDouble(), (float)life[1].GetDouble())
                    : (0.4f, 0.9f);
                Vector3 velMin = EnvironmentalFx.OptionalVec3(p, "velocity_min", new Vector3(-0.08f, 0.12f, -0.08f));
                Vector3 velMax = EnvironmentalFx.OptionalVec3(p, "velocity_max", new Vector3(0.08f, 0.35f, 0.08f));
                Vector3 accel = EnvironmentalFx.OptionalVec3(p, "acceleration", Vector3.Zero);
                Vector3 localOffset = EnvironmentalFx.OptionalVec3(p, "offset", Vector3.Zero);
                float flipbookFps = EnvironmentalFx.OptionalFloat(p, "flipbook_fps", 0f);
                PresentationParticleSizeMode sizeMode = p.TryGetProperty("size_mode", out JsonElement smEl) && smEl.GetString() == "screen"
                    ? PresentationParticleSizeMode.Screen
                    : PresentationParticleSizeMode.World;
                PresentationParticleBlendMode blend = p.TryGetProperty("blend", out JsonElement bEl) && bEl.GetString() == "additive"
                    ? PresentationParticleBlendMode.Additive
                    : PresentationParticleBlendMode.Alpha;
                float softness = EnvironmentalFx.OptionalFloat(p, "softness", 0f);
                bool backdrop = EnvironmentalFx.OptionalBool(p, "backdrop", false);
                PresentationParticleScalarKey[] sizeCurve = EnvironmentalFx.ParseSizeCurve(p);
                PresentationParticleColorKey[] colorCurve = EnvironmentalFx.ParseColorCurve(p);

                ulong logicalId = nextEmitterId++;
                string signalId = $"tales.attfx.{fxDef.Id}.{logicalId}";
                PresentationParticleDescriptor desc = new(
                    logicalId,
                    signalId,
                    new PresentationAnchor(PresentationAnchorKind.World, Vector3.Zero, 0, Vector3.Zero),
                    vis,
                    spriteRef,
                    frameCount,
                    rate,
                    burst,
                    lifeMin,
                    lifeMax,
                    velMin,
                    velMax,
                    accel,
                    sizeCurve,
                    colorCurve,
                    flipbookFps,
                    logicalId,
                    maxParticles,
                    Visible: false,
                    HasCollision: false,
                    new PresentationParticleCollision(),
                    ReadOnlyMemory<PresentationParticleCollisionVolume>.Empty,
                    sizeMode,
                    blend,
                    softness,
                    backdrop);
                PresentationEmitter handle = _host.Engine.Presentation.CreateEmitter(desc);
                emitters.Add(new FxEmitter(handle, desc, localOffset, sizeCurve, colorCurve));
            }
        }

        if (json.TryGetProperty("lights", out JsonElement lightList))
        {
            foreach (JsonElement l in lightList.EnumerateArray())
            {
                Vector3 rgb = EnvironmentalFx.ParseRgb(l.GetProperty("color").GetString()!);
                float intensity = EnvironmentalFx.OptionalFloat(l, "intensity", 1.2f);
                float range = EnvironmentalFx.OptionalFloat(l, "range", 2.5f);
                Vector3 localOffset = EnvironmentalFx.OptionalVec3(l, "offset", Vector3.Zero);
                float flickerSpeed = EnvironmentalFx.OptionalFloat(l, "flicker_speed", 0f);
                float flickerAmount = EnvironmentalFx.OptionalFloat(l, "flicker_amount", 0f);
                ulong lightId = nextLightId++;
                Light handle = _host.Engine.Graphics.CreateLight(EnvironmentalFx.PointLightRequest(lightId, false, Vector3.Zero, rgb, intensity, range));
                lights.Add(new FxLight(handle, lightId, rgb, intensity, range, localOffset, flickerSpeed, flickerAmount));
            }
        }

        if (json.TryGetProperty("sprites", out JsonElement spriteList))
        {
            int sIdx = 0;
            foreach (JsonElement s in spriteList.EnumerateArray())
            {
                string sPath = $"$.sprites[{sIdx++}]";
                if (rules.TryReference(fxDef, $"{sPath}.asset") is not Definition asset
                    || _host.TextureFor(set, asset) is not RenderResource tex
                    || !rules.ImageSizes.TryGetValue(asset, out (int Width, int Height) imgSize))
                {
                    continue;
                }

                float height = EnvironmentalFx.OptionalFloat(s, "height", 0.35f);
                Vector3 localOffset = EnvironmentalFx.OptionalVec3(s, "offset", Vector3.Zero);
                BillboardMode billboard = s.TryGetProperty("billboard", out JsonElement bb) && bb.GetString() == "cylindrical"
                    ? BillboardMode.Cylindrical
                    : BillboardMode.Spherical;
                SpriteBlendMode blend = s.TryGetProperty("blend", out JsonElement bl) && bl.GetString() == "additive"
                    ? SpriteBlendMode.Additive
                    : SpriteBlendMode.Alpha;
                float softness = EnvironmentalFx.OptionalFloat(s, "softness", 0f);
                Color tint = EnvironmentalFx.ParseColor(s, "tint", new Color(1f, 1f, 1f, 1f));
                Vector3 emissionRgb = s.TryGetProperty("emission_color", out JsonElement ec) ? EnvironmentalFx.ParseRgb(ec.GetString()!) : Vector3.Zero;
                float emissionIntensity = EnvironmentalFx.OptionalFloat(s, "emission_intensity", emissionRgb != Vector3.Zero ? 1f : 0f);
                Vector2 worldSize = new(height * imgSize.Width / Math.Max(1, imgSize.Height), height);

                SpriteAtlas atlas = _host.Engine.Graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(
                    tex,
                    new SpriteAtlasFrame[] { TextureSampling.Frame(asset, 0, 0, 0, imgSize.Width, imgSize.Height, imgSize, worldSize) }));
                graphicsHandles.Add(atlas);
                SpriteMaterialDescriptor mat = new(
                    SpriteLightingMode.Unlit,
                    default,
                    default,
                    0f,
                    0f,
                    SpriteAlphaMode.Blend,
                    0f,
                    SpriteShadowPolicy.None,
                    blend,
                    softness,
                    default,
                    emissionRgb,
                    emissionIntensity,
                    default,
                    0f,
                    false);
                Appearance app = _host.Engine.Graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
                    atlas,
                    0,
                    new Vector2(0.5f, 0.5f),
                    Vector2.One,
                    billboard,
                    SpriteSizeMode.World,
                    16,
                    SpriteDepthPolicy.Default,
                    tint,
                    mat));
                graphicsHandles.Add(app);
                sprites.Add(new FxSprite(nextObjectId++, app, localOffset));
            }
        }
    }

    /// <summary>Height-scaled 2D socket anchor offsets for baked sprite figures (facing right by default).</summary>
    internal static Vector3 SpriteSocketAnchor(string socket, float height, bool faceRight)
    {
        float dir = faceRight ? 1f : -1f;
        return socket.Trim().ToLowerInvariant() switch
        {
            "hand_r" or "weapon_r" => new Vector3(dir * 0.24f * height, 0.48f * height, 0.04f),
            "hand_l" or "weapon_l" or "offhand" => new Vector3(-dir * 0.22f * height, 0.45f * height, 0.05f),
            "back" => new Vector3(-dir * 0.14f * height, 0.56f * height, -0.04f),
            "head" => new Vector3(0f, 0.86f * height, 0.04f),
            "waist" => new Vector3(dir * 0.12f * height, 0.38f * height, 0.04f),
            _ => new Vector3(dir * 0.20f * height, 0.50f * height, 0.04f),
        };
    }

    /// <summary>An attachment's own transform, in the space of the joint it rides, after the socket's grip.</summary>
    private static Transform OnGrip(Transform grip, Transform local) => new(
        grip.Translation + Vector3.Transform(local.Translation * grip.Scale, grip.Rotation),
        grip.Rotation * local.Rotation,
        grip.Scale * local.Scale);

    /// <summary>Where an attachment's fx sits: its fx offset composed from the joint's model-space pose and the current host placement (never the previous frame's world pose, #12001), or on the socket's rest position before the Engine has posed it.</summary>
    private static Vector3 FxAnchorOn(FigureSocket socket, JointPoses poses, Transform hostPlacement, Transform local, Vector3 fxOffset)
    {
        AnimationJointPoseResult? pose = socket.Instance is AnimationInstance instance ? poses.Read(instance) : null;
        Transform jointWorld = pose is { Reported: true } reported && socket.JointIndex >= 0 && socket.JointIndex < reported.Joints.Length
            ? FigurePose.Compose(hostPlacement, reported.Joints.Span[socket.JointIndex].Model)
            : new Transform(
                hostPlacement.Translation + Vector3.Transform(socket.RestPosition * hostPlacement.Scale, hostPlacement.Rotation),
                hostPlacement.Rotation,
                hostPlacement.Scale);
        Vector3 localFx = (local.Translation + Vector3.Transform(fxOffset, local.Rotation)) * jointWorld.Scale;
        return jointWorld.Translation + Vector3.Transform(localFx, jointWorld.Rotation);
    }

    /// <summary>Joint poses read once per animation instance in one pass.</summary>
    private sealed class JointPoses(IAnimationService animation)
    {
        private readonly Dictionary<AnimationInstance, AnimationJointPoseResult> _read = [];

        public AnimationJointPoseResult Read(AnimationInstance instance)
        {
            if (!_read.TryGetValue(instance, out AnimationJointPoseResult pose))
            {
                pose = animation.ReadJointPose(instance);
                _read[instance] = pose;
            }

            return pose;
        }
    }

    internal static Quaternion EulerDegreesToQuaternion(Vector3 deg)
    {
        const float ToRad = MathF.PI / 180f;
        return Quaternion.CreateFromYawPitchRoll(deg.Y * ToRad, deg.X * ToRad, deg.Z * ToRad);
    }

    private static string BuildSignature(IReadOnlyList<EquippedAttachment> list)
    {
        if (list.Count == 0)
        {
            return string.Empty;
        }

        return string.Join("|", list.Select(e => $"{e.Socket}:{e.Attachment.QualifiedId}:{e.FxOverride?.QualifiedId ?? ""}"));
    }

    private sealed class FxEmitter(
        PresentationEmitter handle,
        PresentationParticleDescriptor descriptor,
        Vector3 localOffset,
        PresentationParticleScalarKey[] sizeCurve,
        PresentationParticleColorKey[] colorCurve)
    {
        private PresentationParticleDescriptor _descriptor = descriptor;
        private Vector3 _lastOrigin = new(float.NaN, float.NaN, float.NaN);
        private bool _lastVisible;

        public void Update(IEngineContext engine, Vector3 anchor, bool visible)
        {
            Vector3 origin = anchor + localOffset;
            if (_lastVisible == visible && Vector3.DistanceSquared(_lastOrigin, origin) < 1e-6f)
            {
                return;
            }

            _lastOrigin = origin;
            _lastVisible = visible;
            PresentationParticleDescriptor d = _descriptor;
            _descriptor = new PresentationParticleDescriptor(
                d.LogicalId,
                d.SignalId,
                new PresentationAnchor(PresentationAnchorKind.World, origin, 0, Vector3.Zero),
                d.Visual,
                d.Sprite,
                d.SpriteFrameCount,
                d.RatePerSecond,
                d.BurstCount,
                d.LifetimeMinSeconds,
                d.LifetimeMaxSeconds,
                d.VelocityMin,
                d.VelocityMax,
                d.Acceleration,
                sizeCurve,
                colorCurve,
                d.FlipbookFramesPerSecond,
                d.Seed,
                d.MaxParticles,
                visible,
                d.HasCollision,
                d.Collision,
                d.CollisionVolumes,
                d.SizeMode,
                d.Blend,
                d.SoftnessMetres,
                d.Backdrop);
            engine.Presentation.UpdateEmitter(handle, _descriptor);
        }

        public void Dispose() => handle.Dispose();
    }

    private sealed class FxLight(Light handle, ulong id, Vector3 rgb, float baseIntensity, float range, Vector3 localOffset, float flickerSpeed, float flickerAmount)
    {
        private Vector3 _lastPos;
        private bool _lastVisible;

        public void Update(IEngineContext engine, Vector3 anchor, bool visible, double elapsedSeconds)
        {
            _lastPos = anchor + localOffset;
            _lastVisible = visible;
            float intensity = ComputeIntensity(elapsedSeconds);
            engine.Graphics.UpdateLight(new LightUpdateRequest(handle, EnvironmentalFx.PointLightRequest(id, visible, _lastPos, rgb, intensity, range)));
        }

        public void Tick(IEngineContext engine, double elapsedSeconds)
        {
            if (!_lastVisible || flickerSpeed <= 0f || flickerAmount <= 0f)
            {
                return;
            }

            engine.Graphics.UpdateLight(new LightUpdateRequest(handle, EnvironmentalFx.PointLightRequest(id, true, _lastPos, rgb, ComputeIntensity(elapsedSeconds), range)));
        }

        private float ComputeIntensity(double t)
        {
            if (flickerSpeed <= 0f || flickerAmount <= 0f)
            {
                return baseIntensity;
            }

            float wave = (0.65f * MathF.Sin((float)(t * flickerSpeed * MathF.Tau)))
                + (0.35f * MathF.Sin((float)(t * flickerSpeed * 1.73f * MathF.Tau) + 1.1f));
            return MathF.Max(0f, baseIntensity * (1f + (wave * flickerAmount)));
        }

        public void Dispose() => handle.Dispose();
    }

    private sealed record FxSprite(ulong ObjectId, Appearance Appearance, Vector3 LocalOffset);

    private sealed class Mounted(
        string socket,
        ulong objectId,
        Appearance? visual,
        SpritePlayback? playback,
        bool isSprite,
        Vector3 offset,
        Vector3 rotationDeg,
        float scale,
        Vector3 fxOffset,
        string handPose,
        List<IDisposable> graphicsHandles,
        List<FxEmitter> fxEmitters,
        List<FxLight> fxLights,
        List<FxSprite> fxSprites)
    {
        private string _paintedSignature = "";
        private bool _paintedAny;

        /// <summary>The glTF materials of a mesh that takes its wearer's palette; empty for one that keeps its own colours, a sprite or a puppet.</summary>
        public IReadOnlyList<GlbMaterialSlot> Slots { get; init; } = [];

        /// <summary>Paints its materials with the wearer's <paramref name="palette"/> when that changed; a mesh no palette has painted makes no call.</summary>
        public void Paint(IGraphicsService graphics, IReadOnlyDictionary<string, string> palette)
        {
            if (Slots.Count == 0 || Visual is not Appearance visual)
            {
                return;
            }

            string signature = FigurePalette.Signature(palette);
            if (signature == _paintedSignature)
            {
                return;
            }

            _paintedSignature = signature;
            MeshMaterialFactors[] factors = GlbMaterialSlot.PaintAll(Slots, palette);
            if (factors.Length == 0 && !_paintedAny)
            {
                return;
            }

            graphics.UpdateStaticMeshMaterialFactors(new StaticMeshMaterialFactorsRequest(visual, factors));
            _paintedAny = factors.Length > 0;
        }

        public string Socket { get; } = socket;

        public ulong ObjectId { get; } = objectId;

        public Appearance? Visual { get; } = visual;

        public SpritePlayback? Playback { get; } = playback;

        public bool IsSprite { get; } = isSprite;

        public Vector3 Offset { get; } = offset;

        public Vector3 RotationDeg { get; } = rotationDeg;

        public float Scale { get; } = scale;

        public Vector3 FxOffset { get; } = fxOffset;

        public string HandPose { get; } = handPose;

        public void UpdateFx(IEngineContext engine, Vector3 worldAnchor, Vector3 spriteAnchor, bool visible, double elapsedSeconds, SceneFacts facts, FigureSocket? boundSocket, Transform boundLocal)
        {
            foreach (FxEmitter emitter in fxEmitters)
            {
                emitter.Update(engine, worldAnchor, visible);
            }

            foreach (FxLight light in fxLights)
            {
                light.Update(engine, worldAnchor, visible, elapsedSeconds);
            }

            foreach (FxSprite sprite in fxSprites)
            {
                if (boundSocket is FigureSocket socket)
                {
                    // Bind mounted FX sprites directly to the animated skeleton socket so they follow
                    // bone animations every frame even at fixed aim with no scene republish (#12001).
                    // Match FxAnchorOn's joint-space origin without scaling FxOffset by attachment scale.
                    Vector3 jointLocalPos = boundLocal.Translation + Vector3.Transform(FxOffset + sprite.LocalOffset, boundLocal.Rotation);
                    facts.Appearances.Add(new AppearanceFact(
                        sprite.ObjectId,
                        true,
                        socket.ParentObjectId,
                        new Transform(jointLocalPos, Quaternion.Identity, Vector3.One),
                        sprite.Appearance,
                        visible,
                        facts.Layer));
                    facts.JointAttachments.Add(new MeshJointAttachment(sprite.ObjectId, socket.Joint));
                }
                else
                {
                    facts.Appearances.Add(new AppearanceFact(
                        sprite.ObjectId,
                        false,
                        0,
                        new Transform(spriteAnchor + sprite.LocalOffset, Quaternion.Identity, Vector3.One),
                        sprite.Appearance,
                        visible,
                        facts.Layer));
                }
            }
        }

        public void UpdateFxAnchorOnly(IEngineContext engine, Vector3 anchor, bool visible, double elapsedSeconds)
        {
            foreach (FxEmitter emitter in fxEmitters)
            {
                emitter.Update(engine, anchor, visible);
            }

            foreach (FxLight light in fxLights)
            {
                light.Update(engine, anchor, visible, elapsedSeconds);
            }
        }

        public bool TickFx(IEngineContext engine, PlaybackFrames frames, double elapsedSeconds)
        {
            foreach (FxLight light in fxLights)
            {
                light.Tick(engine, elapsedSeconds);
            }

            _ = frames;
            return false;
        }

        public void Retire(List<IDisposable> retired)
        {
            foreach (FxEmitter emitter in fxEmitters)
            {
                emitter.Dispose();
            }

            foreach (FxLight light in fxLights)
            {
                light.Dispose();
            }

            retired.AddRange(graphicsHandles);
        }
    }
}
