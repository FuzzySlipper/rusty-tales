using RustyTales.Core.Campaigns;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    internal static readonly ObjectKind SheetAnimationEntryKind = new(
    [
        new("frames", new ListKind(new IntegerKind()), true, "Frame numbers in play order, counting from 0."),
        new("fps", new NumberKind(), false, "Uniform frames per second (> 0). Required when \"frame_delays_ms\" is omitted; when both are present, \"frame_delays_ms\" takes precedence."),
        new("frame_delays_ms", new ListKind(new NumberKind()), false, "Optional per-frame display durations in milliseconds (each > 0), matched 1:1 with \"frames\". Takes precedence over \"fps\"."),
        new("loop", new BooleanKind(), false, "Repeat (true, the default) or play once and hold the last frame."),
        new("loop_from", new IntegerKind(), false, "Optional 0-based index into \"frames\" where repeating resumes after the first pass when \"loop\" is true (0 <= loop_from < frames.length; defaults to 0). Ignored when \"loop\" is false."),
        new("directional", new BooleanKind(), false, "directional_stills only: whether frame numbers are pose indices expanded across all views (true, the default) or raw atlas frame indices shown identically from every angle (false, ideal for death/explosion clips)."),
        new("clip", new TextKind(), false, "With a \"puppet\" or \"vdtm\": the clip this animation plays, when its name differs (a \"hit\" animation baked from the clip \"recoil\")."),
    ]);

    public static DefinitionType Figure { get; } = new(
        "figure",
        "How a character, class, tactics body, item, terrain, spell, condition, action, track, currency or event looks: the sprite drawn for it in combat and in the 3D view, what an item puts on "
        + "a character's figure, or the UI icon drawn for a spell, condition, action, track, currency or map event. Rulesets carry no art, so figures live in a campaign or extension that requires both the ruleset and an assets module. "
        + "Give exactly one subject field (character, class, body, item, terrain with combat, spell, condition, action, track, currency, or event); a module set has at most one figure for each.",
        [
            new("character", new ReferenceKind("character"), false, "The character it draws."),
            new("class", new ReferenceKind("class"), false, "The class it draws (for every character of the class, unless the character's look names its own sheet)."),
            new("body", new ReferenceKind("body"), false, "The tactics body it draws in a real-time area: every body placed with it that isn't the party. Its steps, turns and knockbacks move the figure, and its timed actions play the figure's windup, commit, effect and recovery animations."),
            new("item", new ReferenceKind("item"), false, "The item it shows: with wears, what it dresses its wearer in; with icon, how inventories draw it; with attachment/attachments, what mounts on sockets; with viewmodel, its first-person held-weapon sprite sheet. An item figure has no sprite."),
            new("spell", new ReferenceKind("spell"), false, "The spell it binds an icon to (displayed on combat action buttons, spellbooks, and sheets)."),
            new("condition", new ReferenceKind("condition"), false, "The status condition it binds an icon to (displayed on party cards, combat rosters, and sheets)."),
            new("action", new ReferenceKind("action"), false, "The combat action it binds an icon to (displayed on the combat action bar)."),
            new("track", new ReferenceKind("track"), false, "The vital or resource track it binds an icon to (for example HP or MP)."),
            new("currency", new ReferenceKind("currency"), false, "The currency it binds an icon to (displayed beside balances and shop prices)."),
            new("event", new ReferenceKind("event"), false, "The campaign event it binds a map/journal marker icon to."),
            new("combat", new ReferenceKind("combat"), false, "With terrain: the combat definition whose field declares it."),
            new("terrain", new TextKind(), false, "A terrain key the combat's field declares, for example \"#\": the sprite stands on every cell of it."),
            new("sprite", new ReferenceKind("asset", "figure"), false, "The sheet or model that draws it (a figure slot). Character, class, body and terrain figures need either \"sprite\" or (for character, class, or body) \"cube_object\"."),
            new("cube_object", new ReferenceKind("asset", "cube_object"), false, "With body, character, or class (mutually exclusive with \"sprite\"): optional small-cube 3D voxel object (.cubeobject) drawn in place of a flat sprite (for example explosive barrels or cube props)."),
            new("surfaces", new ReferenceKind("surface_set"), false, "With cube_object: optional surface_set supplying materials for the cube object when the area is not a voxels area or uses another surface set."),
            new("materials", new MapKind(new TextKind(), new TextKind()), false, "With cube_object: optional remap from the .cubeobject's surface names to surface names in the area's (or figure's) surface_set."),
            new("scale", new NumberKind(), false, "With cube_object: optional uniform scale multiplier (> 0; defaults to 1.0)."),
            new("combat_scale", new NumberKind(), false, "With character or class: optional uniform scale multiplier applied to this figure in CombatScene (> 0; defaults to 1.0). Does not affect exploration AreaScene."),
            new("icon", new ReferenceKind("asset", "picture"), false, "A small picture for lists, such as the combat roster or, for an item, its inventory tile (a picture slot)."),
            new("unknown_sprite", new ReferenceKind("asset", "figure"), false, "With character: optional silhouette or generic figure sheet drawn in combat while the character's group is unidentified."),
            new("unknown_icon", new ReferenceKind("asset", "picture"), false, "With character: optional icon picture shown in lists while the character's group is unidentified."),
            new("wears", new MapKind(new TextKind(), new TextKind()), false,
                "With item: the wardrobe choices a character's figure wears while the item is equipped, for example { \"outfit\": \"plate\" }: "
                + "params and choices of the figure sheets' \"wardrobe\". They take the place of the character's own look choices for those params; "
                + "when two equipped items set one param, the one listed first in the character's equipment wins. A sheet without that choice draws its own."),
            new("attachment", new ReferenceKind("attachment"), false,
                "With item: standalone equipment attachment (weapon, shield, torch, staff) mounted on its socket while the item is equipped."),
            new("attachments", new MapKind(new TextKind(), new ReferenceKind("attachment")), false,
                "With item: per-socket attachment map overriding or combining sockets (for example { \"hand_r\": \"art:blade\", \"hand_l\": \"art:buckler\" }). Mutually exclusive with \"attachment\"."),
            new("fx", new ReferenceKind("fx"), false,
                "With item (and attachment/attachments): optional looping enchantment fx overlay applied to the mounted attachment(s), overriding the attachment's own fx."),
            new("viewmodel", Shared.Viewmodel, false,
                "With item: optional first-person held-weapon viewmodel sprite sheet and muzzle-flash overlay rendered at the bottom of the 3D viewport when equipped by the party leader (overrides any viewmodel declared on the item itself, keeping rulesets art-free)."),
            new("world_mesh", new ReferenceKind("asset", "mesh"), false,
                "With item: optional static binary glTF (.glb) mesh asset drawn when this item rests on the floor or a tabletop (overrides any world_mesh declared on the item itself, keeping rulesets art-free)."),
            new("world_scale", new NumberKind(), false,
                "With item: optional uniform scale multiplier (> 0; defaults to 1.0) for world_mesh."),
            new("portrait", new ReferenceKind("asset", "picture"), false,
                "With class or character: optional default portrait image or sheet asset used when a character does not specify its own portrait."),
            new("portrait_states", new MapKind(new TextKind(), new ReferenceKind("asset", "picture")), false,
                "With class or character: optional state/condition portrait overrides (for example { \"hurt\": \"art:knight_hurt\", \"critical\": \"art:knight_crit\", \"dead\": \"art:knight_dead\", \"guarding\": \"art:knight_guard\" })."),
            new("wardrobe_portraits", new MapKind(new TextKind(), new ReferenceKind("asset", "picture")), false,
                "With class: optional wardrobe-synced portrait overrides keyed by \"param=choice\" (for example { \"outfit=plate\": \"art:knight_plate_portrait\" })."),
            new("animations", new MapKind(new TextKind(), SheetAnimationEntryKind), false,
                "With character, class, or body (when sprite is a sheet): optional named combat/world sprite animation sequences (such as idle, attack, cast, hurt, death) overriding or extending the sprite sheet's animations."),
        ],
        """
        { "type": "figure", "id": "skeleton", "character": "classic:skeleton", "sprite": "placeholder-art:skeleton", "icon": "placeholder-art:skull" }
        """);

    public static DefinitionType Variable { get; } = new(
        "variable",
        "A campaign or area variable: declared with a type and an initial value, read as campaign.var.<id> or area.var.<id>. Area values are separate for every area and changed by set events in the current area. Undeclared variables are errors.",
        [
            new("value_type", new EnumKind(["number", "boolean", "text"]), true, "Its type."),
            new("initial", new ExpressionKind(null, Roots.None), false, "Its value when the campaign starts, of its type, for example \"false\" or \"0\". Give this or pick."),
            new("pick", new ListKind(new ObjectKind(
            [
                new("value", new ExpressionKind(null, Roots.None), true, "One value it may start with, of its type, such as \"'chapel'\"."),
                new("weight", new IntegerKind(), false, "How likely this value is against the others (default 1; at least 1)."),
            ])), false, "Campaign variables only: values to start with, one drawn per campaign from its seed (keyed by the variable, so other draws don't move it). Existing when guards then do the rest, such as which town holds the relic."),
            new("scope", new EnumKind(["campaign", "area"]), false, "Where its value lives: campaign (the default) is shared by the whole adventure; area gives each area its own value and is read as area.var.<id>."),
            new("description", new TextKind(), false, "What it records."),
        ],
        """
        { "type": "variable", "id": "gate_open", "value_type": "boolean", "initial": "false" }
        """);

    /// <summary>The scope a campaign variable's pick draws from, keyed by the variable's qualified ID.</summary>
    public const string VariablePickScope = "tales.campaign.pick";

    internal static readonly ObjectKind FigureClipMapEntryKind = new(
    [
        new("clip", new TextKind(), true, "The name of the glTF animation this animation plays."),
        new("loop", new BooleanKind(), false, "Repeat (true, the default) or play once and hold the last pose."),
    ]);

    internal static readonly ObjectKind FigureSocketEntryKind = new(
    [
        new("joint", new TextKind(), true, "The name of the skin joint (glTF node or Mixamo bone such as \"mixamorig:RightHand\") the socket rides."),
        new("offset", new ListKind(new NumberKind(), 3), false, "[x, y, z] grip position in the joint's space, in model units. Defaults to the joint's origin."),
        new("rotation", new ListKind(new NumberKind(), 3), false, "[x, y, z] grip rotation in degrees (applied yaw, pitch, roll). Defaults to none."),
        new("scale", new NumberKind(), false, "Grip scale. Defaults to 1."),
    ]);

    internal static readonly ObjectKind ParahumanBundleConfigKind = new(
    [
        new("base", new TextKind(), true, "Path to the base MPFB2 Parahuman pack manifest.json (relative to the module, or cross-module \"module:relative/path.json\" referencing a required module, for example \"parahuman-base:people/parahuman/base/manifest.json\")."),
        new("overlay", new TextKind(), false, "Optional path to a parahuman-overlay/1 theme pack manifest.json layered onto base (relative or \"module:relative/path.json\")."),
        new("overlays", new ListKind(new TextKind()), false, "Optional ordered list of parahuman-overlay/1 manifest.json paths layered onto base (relative or \"module:relative/path.json\"; applied after \"overlay\" if both are given; later overlays win)."),
        new("clips", new TextKind(), true, "Path to the shared Mixamo/UAL1 animation clip pack (.clips.glb or .glb), relative to this module or \"module:relative/path.glb\" in a required module."),
        new("lod", new EnumKind(["low", "medium"]), false, "Mesh detail built by ICharactersService: \"low\" (~3.1k tris, default, ideal for crowds/townsfolk) or \"medium\" (~26.8k tris, foreground)."),
        new("skin_texture_size", new IntegerKind(), false, "Composited skin/face texture side in texels (>= 0; 0 draws untextured skin tone; default 256)."),
        new("nearest", new BooleanKind(), false, "Nearest-neighbor sampling for pixel-art skin and iris textures (default true)."),
        new("hips_joint", new TextKind(), false, "Root hips joint whose clip translation is fitted to each body's HipsScale (default \"mixamorig:Hips\")."),
        new("clip_producer", new TextKind(), false, "Optional producer metadata string passed to Engine clip association (default \"RustyTales Parahuman\")."),
        new("clip_license", new TextKind(), false, "Optional license metadata string passed to Engine clip association (default \"Module\")."),
    ]);

    internal static readonly ObjectKind ParahumanWardrobePatchKind = new(
    [
        new("wardrobe", new MapKind(new TextKind(), new TextKind()), false, "3D wardrobe piece overrides merged into recipe.wardrobe (use \"none\" or empty string to remove a slot)."),
        new("wardrobeTints", new MapKind(new TextKind(), new TextKind()), false, "Optional hex tint overrides merged into recipe.wardrobeTints."),
        new("params", new MapKind(new TextKind(), new TextKind()), false, "Optional string parameter overrides merged into recipe.params (for example \"outfit.armor\": \"plate\", \"outfit.top\": \"tunic\")."),
    ]);

    public static DefinitionType ParahumanBundle { get; } = new(
        "parahuman_bundle",
        "A shared Engine Parahuman bundle declaration referenced by figure.kind \"parahuman\" assets: names the base MPFB2 manifest, optional theme overlays, shared Mixamo/UAL1 .clips.glb clip pack, LOD/sampling defaults, and shared clip/socket aliases.",
        [
            new("base", new TextKind(), true, "Path to the base MPFB2 Parahuman pack manifest.json (relative to this module or \"module:relative/path.json\" in a required module)."),
            new("overlay", new TextKind(), false, "Optional path to a parahuman-overlay/1 theme pack manifest.json layered onto base (relative or \"module:relative/path.json\")."),
            new("overlays", new ListKind(new TextKind()), false, "Optional ordered list of parahuman-overlay/1 manifest.json paths layered onto base (relative or \"module:relative/path.json\"; later overlays win)."),
            new("clips", new TextKind(), true, "Path to the shared Mixamo/UAL1 animation clip pack (.clips.glb or .glb), relative or \"module:relative/path.glb\"."),
            new("lod", new EnumKind(["low", "medium"]), false, "Default mesh detail: \"low\" (default) or \"medium\"."),
            new("skin_texture_size", new IntegerKind(), false, "Default composited skin/face texture side in texels (>= 0; default 256)."),
            new("nearest", new BooleanKind(), false, "Default nearest-neighbor skin/iris sampling (default true)."),
            new("hips_joint", new TextKind(), false, "Root hips joint fitted by body.HipsScale (default \"mixamorig:Hips\")."),
            new("clip_producer", new TextKind(), false, "Optional producer metadata string for clip association."),
            new("clip_license", new TextKind(), false, "Optional license metadata string for clip association."),
            new("default_clips", new MapKind(new TextKind(), FigureClipMapEntryKind), false, "Default figure animation map (idle, walk, work, talk, sit, hold_lantern, attack, cast, ...) shared by all parahuman assets referencing this bundle; individual assets can override entries in figure.clips."),
            new("default_sockets", new MapKind(new TextKind(), FigureSocketEntryKind), false, "Default joint sockets shared by all parahuman assets referencing this bundle (built-in Mixamo defaults hand_r -> mixamorig:RightHand, hand_l -> mixamorig:LeftHand, back -> mixamorig:Spine2, head -> mixamorig:Head are always available)."),
        ],
        """
        {
          "type": "parahuman_bundle",
          "id": "britannia_folk",
          "base": "people/parahuman/base/manifest.json",
          "overlay": "people/parahuman/britannia-medieval/manifest.json",
          "clips": "people/parahuman/townsfolk.clips.glb",
          "lod": "low",
          "skin_texture_size": 256,
          "nearest": true,
          "default_clips": {
            "idle": { "clip": "idle", "loop": true },
            "walk": { "clip": "walk", "loop": true },
            "work": { "clip": "work", "loop": true },
            "talk": { "clip": "talk", "loop": true }
          }
        }
        """);

    internal static readonly ObjectKind FigureRagdollFieldKind = new(
    [
        new("preset", new EnumKind(["humanoid", "auto"]), false, "Automatic ragdoll builder preset: \"humanoid\" (default: matches Mixamo/Parahuman/Rigify humanoid limbs and torso) or \"auto\" (builds capsules from the rig's joint tree). Ignored when explicit \"bones\" are provided."),
        new("friction", new NumberKind(), false, "Bone surface friction (>= 0; default 0.6)."),
        new("restitution", new NumberKind(), false, "Bone bounce restitution (0..1; default 0.05)."),
        new("linear_damping", new NumberKind(), false, "Linear velocity damping (>= 0; default 0.25)."),
        new("angular_damping", new NumberKind(), false, "Angular velocity damping (>= 0; default 0.4)."),
        new("bones", new ListKind(new ObjectKind(
        [
            new("joint", new TextKind(), true, "Skeleton joint name this ragdoll body hangs from."),
            new("end_joint", new TextKind(), false, "Optional descendant joint name the body spans toward at rest."),
            new("length", new NumberKind(), false, "Length in metres along the joint's +Y when end_joint is omitted (default 0.25)."),
            new("shape", new EnumKind(["capsule", "box"]), false, "Collider shape: \"capsule\" (default) or \"box\"."),
            new("radius", new NumberKind(), false, "Capsule radius or box half-width in metres (default 0.08)."),
            new("half_depth", new NumberKind(), false, "Box half-depth along joint Z in metres (default equals radius)."),
            new("mass", new NumberKind(), false, "Bone mass in kg (> 0; default 4.0)."),
            new("animated", new BooleanKind(), false, "If true, this bone follows the animated pose kinematically instead of simulating (useful for partial ragdolls, tails, or capes)."),
        ])), false, "Optional explicit ragdoll bone list (overrides preset)."),
        new("links", new ListKind(new ObjectKind(
        [
            new("parent", new IntegerKind(), true, "Index into bones of the parent bone."),
            new("child", new IntegerKind(), true, "Index into bones of the child bone."),
            new("axis", new ListKind(new NumberKind(), 3), false, "Hinge or twist axis [x, y, z] in the child joint's rest frame (default [1, 0, 0])."),
            new("kind", new EnumKind(["cone", "hinge"]), false, "Joint limit kind: \"cone\" (default, ball/socket with swing + twist) or \"hinge\" (elbow/knee)."),
            new("swing", new NumberKind(), false, "Cone swing half-angle limit in degrees (default 45)."),
            new("min_angle", new NumberKind(), false, "Hinge or cone twist minimum angle in degrees (default -30)."),
            new("max_angle", new NumberKind(), false, "Hinge or cone twist maximum angle in degrees (default 30)."),
            new("damping", new NumberKind(), false, "Joint angular damping in N*m*s/rad (>= 0; default 1.5)."),
        ])), false, "Optional explicit joint links between bones (when omitted with explicit bones, inferred from the rig hierarchy)."),
    ]);

    /// <summary>A model asset's figure block: what draws it and how it stands, plays and holds things.</summary>
    internal static readonly ObjectKind FigureFieldKind = new(
    [
        new("kind", new TextKind(), true, "The figure renderer that draws the asset: \"rigged_glb\" for a skinned .glb model, \"parahuman\" for an Engine ICharactersService parahuman/1 JSON recipe, \"directional_stills\" for a sheet of views, or a kind a native domain registers (`tales schema renderers`)."),
        new("height", new NumberKind(), false, "A model: how tall the figure stands, in cells, from the model's lowest point to its highest; the model is scaled to it. Required for rigged_glb; optional for parahuman (defaults to the baked CharacterBody.Height in metres); a sheet stands its own \"height\"."),
        new("views", new IntegerKind(), false, "directional_stills: how many views of the figure the sheet holds, evenly around it (1, 2, 4, 8 or 16). Frame p * view_frames + v is pose p seen from view v: view 0 from in front, then each a turn of 360 / views degrees clockwise (from above) around the figure, so of 8, view 2 is its right side, 4 its back and 6 its left."),
        new("view_frames", new IntegerKind(), false, "directional_stills: optional number of unique stored views per pose when symmetric angles are mirrored (for example 5 unique views for an 8-angle Doom-style sheet with mirror { \"5\": 3, \"6\": 2, \"7\": 1 }). Defaults to \"views\"."),
        new("mirror", new MapKind(new TextKind(), new IntegerKind()), false, "directional_stills: optional map from view index (as string, e.g. \"5\", \"6\", \"7\") to a source view index rendered horizontally mirrored (for symmetric Doom-style sprite sheets)."),
        new("facing", new NumberKind(), false, "Degrees about +Y that turn the model to look along +Z (glTF's forward). Defaults to 0; 180 for a model authored looking along -Z."),
        new("parahuman_bundle", new ReferenceKind("parahuman_bundle"), false, "parahuman only: reference to a declared parahuman_bundle definition providing the base MPFB2 pack, theme overlay(s), and shared Mixamo/UAL1 .clips.glb clip pack. Give either parahuman_bundle or inline bundle."),
        new("bundle", ParahumanBundleConfigKind, false, "parahuman only: inline bundle configuration (base, overlay/overlays, clips, lod, skin_texture_size, nearest) when not referencing a shared parahuman_bundle definition."),
        new("lod", new EnumKind(["low", "medium"]), false, "parahuman only: optional per-figure mesh detail override (\"low\" or \"medium\")."),
        new("skin_texture_size", new IntegerKind(), false, "parahuman only: optional per-figure composited skin texture size override in texels (>= 0)."),
        new("nearest", new BooleanKind(), false, "parahuman only: optional per-figure nearest-neighbor skin/iris sampling override."),
        new("wardrobe_overrides", new MapKind(new TextKind(), ParahumanWardrobePatchKind), false, "parahuman only: optional recipe patch map keyed by \"param=choice\" (matching asset.wardrobe) applied when IFigure.Wear switches equipment/outfits."),
        new("clips", new MapKind(new TextKind(), FigureClipMapEntryKind), false, "The figure's animations by name (idle, walk, work, talk, sit, hold_lantern, attack, cast, hit, die, ...) and the glTF/clip-pack animation each plays."),
        new("palette", new MapKind(new TextKind(), new TextKind()), false, "rigged_glb only: the figure's own colours by zone, \"#rrggbb\" each, for example { \"primary\": \"#5f6e44\", \"secondary\": \"#384034\", \"glow\": \"#ffaa22\" }. A glTF material is in the zone its name starts with: \"primary\", or \"primary.cloth\" and \"primary.metal\" for several materials in one zone. A zone's colour replaces its materials' base colour factor, so it multiplies their base colour texture (paint a neutral grey value texture to keep shading and seams), and replaces the emissive colour of a material that glows. A character's look \"palette\" paints over these, and attachments it holds take the same colours unless they \"keep_colors\". Materials in no zone keep their own colours; a figure without a palette draws its model as authored."),
        new("sockets", new MapKind(new TextKind(), FigureSocketEntryKind), false, "Named places on the figure's joints that attachments and effects are held on, such as hand_r, hand_l, head or back. For parahuman figures, hand_r/hand_l/back/head automatically resolve to Mixamo joints (mixamorig:RightHand, mixamorig:LeftHand, mixamorig:Spine2, mixamorig:Head); any other name falls back to a joint of the same name."),
        new("parts", new MapKind(new TextKind(), new TextKind()), false, "Optional mapping from logical part names (for example \"right_arm\", \"head\") to skeleton joint names collapsed via runtime part-slice hiding (rigged_glb / parahuman). Parabot GLBs also read asset.extras.parabot.parts automatically."),
        new("condition_clips", new MapKind(new TextKind(), new MapKind(new TextKind(), new TextKind())), false, "Optional condition-driven clip overrides keyed by condition ID (local or qualified) -> { animation: replacement_clip }, for example { \"part_leg_actuator_damaged\": { \"walk\": \"limp\" } }."),
        new("condition_hide_parts", new MapKind(new TextKind(), new ListKind(new TextKind())), false, "Optional condition-driven part-visibility hiding keyed by condition ID (local or qualified) -> list of part/slot/joint names to collapse while that condition is active."),
        new("fps_hide_parts", new ListKind(new TextKind()), false, "Optional part/slot/joint names collapsed when rendering this figure as a unified 3D headless first-person body (defaults to [\"head\", \"neck\"])."),
        new("headless_model", new ReferenceKind("asset", "figure"), false, "Optional alternate pre-baked headless figure asset used instead of masking this full figure when fps_viewmodel is \"rigged_body\" or \"headless_figure\"."),
        new("fps_offset", new ListKind(new NumberKind(), 3), false, "Optional [right, up, back] offset in cells relative to the player's world pose when rendering this figure in unified 3D first-person body mode (default [0, 0, -0.18])."),
        new("ragdoll", FigureRagdollFieldKind, false, "Optional physics ragdoll specification for rigged_glb or parahuman figures (defaults to automatic humanoid/rig-tree ragdoll when ragdoll_figure or ragdoll_on_death is triggered)."),
    ]);

    /// <summary>The asset kinds the presentation draws, each an RGBA PNG.</summary>
    public static DefinitionType Asset { get; } = new(
        "asset",
        "A logical asset ID mapped to a file in the module, and what media the file is. Other modules refer to it as module:id, never by path. "
        + "An asset says only what it is; each reference names the slot it fills (picture, figure, wall_set) and the slot decides which media fit, "
        + "so anything that shows a picture shows any visual media (see `tales schema media`). Images are 8-bit RGBA PNGs, the format the Engine renderer admits; "
        + "videos are WebM (.webm), the format the Engine video service plays; audio is Ogg (Vorbis or Opus), WAV or FLAC, the formats the Engine decodes; "
        + "fonts are TrueType (.ttf), OpenType (.otf), WOFF (.woff) or WOFF2 (.woff2), loaded for UI skins through Engine UiFontRequest.",
        [
            new("media", new EnumKind(Media.Types), true, "What the file is: \"image\" (one picture, optionally with named regions), \"sheet\" (equal frames, optionally animated), \"video\" (a WebM cutscene), \"audio\" (a sound or music), \"font\" (a UI typeface), \"model\" (a rigged 3D figure: a binary glTF .glb for \"rigged_glb\" or a parahuman/1 .parahuman.json recipe for \"parahuman\", drawn by its \"figure\" kind), \"mesh\" (a static binary glTF .glb prop or item mesh), or \"cube_object\" (a packed .cubeobject small-cube voxel object built by `rusty asset cube-objects`)."),
            new("sampling", new EnumKind(Media.SamplingModes), false, "Visual scaling: \"nearest\" keeps pixel art sharp (the default), while \"linear\" smoothly scales illustrated art. Omit it for nearest. A linear sheet frame or named region cut from a larger image needs at least 2 pixels on every cropped axis; use nearest for a one-pixel crop."),
            new("file", new TextKind(), true, "Path of the file inside this module, with forward slashes: an 8-bit RGBA PNG for an image or sheet (or a well-formed .svg with viewBox/width/height for DOM-rendered skin UI image slots); a .webm file for video; an Ogg, WAV or FLAC file for audio; a .ttf, .otf, .woff or .woff2 file for a font; a binary glTF (.glb) for a rigged_glb model or static mesh; a parahuman/1 JSON recipe (.parahuman.json / .json) for a parahuman model; or a packed .cubeobject file for a cube_object."),
            new("fallback", new ReferenceKind("asset", "picture"), false, "video only: optional image or sheet asset shown where video can't play (portraits, icons, backdrops) and after a cutscene finishes or is skipped."),
            new("regions", new MapKind(new TextKind(), new ListKind(new IntegerKind(), 4)), false,
                "image only: named pixel rectangles [x, y, width, height] inside the image. A wall set needs wall and door, and may have floor and ceiling."),
            new("frame_size", new ListKind(new IntegerKind(), 2), false,
                "sheet only (required): [width, height] of one frame in pixels. Frames are read left to right, then top to bottom, and the image must be a whole number of frames across and down."),
            new("frame_count", new IntegerKind(), false, "sheet only: how many frames the sheet holds, when the last row isn't full. Defaults to every cell."),
            new("animations", new MapKind(new TextKind(), SheetAnimationEntryKind), false, "sheet only: named animations such as idle, walk, attack, cast, hurt, hit, death or die (supporting uniform \"fps\", per-frame \"frame_delays_ms\", \"loop\", and \"loop_from\"). A picture plays the first; a figure picks by name. Without any, it shows frame 0."),
            new("faces", new EnumKind(["left", "right"]), false, "sheet only: which way the art faces; the renderer flips it to face the other way. A figure needs it."),
            new("anchor", new ListKind(new IntegerKind(), 2), false, "sheet only: the pixel [x, y] in a frame that stands on the floor. Defaults to the bottom centre."),
            new("height", new NumberKind(), false, "sheet only: how tall a frame stands, in cells (a cell is 1 x 1 x 1); the width follows the frame's shape. A figure needs it."),
            new("normal", new TextKind(), false, "sheet only: optional path inside this module to a pixel-aligned linear 8-bit RGBA tangent-space normal atlas matching this sheet's image dimensions and frame_size. Enables lit normal-mapped billboard and directional_stills shading."),
            new("lit", new BooleanKind(), false, "sheet only: whether billboard, directional_stills, or VDTM figures drawn from this sheet use 3D PBR scene lighting (ambient, carried light, area point lights, and dynamic FX lights; VDTM uses vdtm_lit.wgsl). Defaults to false (unlit); automatically true when \"normal\" is provided."),
            new("roughness", new NumberKind(), false, "sheet only: PBR surface roughness in [0, 1] used when lit or normal-mapped (default 0.85)."),
            new("normal_scale", new NumberKind(), false, "sheet only: nonnegative normal-map intensity multiplier used when \"normal\" is provided (default 1.0)."),
            new("alpha_mode", new EnumKind(["opaque", "mask", "blend"]), false, "image or sheet: material alpha handling — for images (such as wall_set): \"opaque\" (default), \"mask\" (alpha-clipped cutout with depth writes so distant geometry/sky shows through transparent silhouettes while floor/ceiling remain opaque), or \"blend\" (semi-transparent); for unlit sheets: \"mask\" (default, writes depth) or \"blend\"."),
            new("alpha_cutoff", new NumberKind(), false, "image or sheet: alpha-test threshold in [0, 1] for \"mask\" mode (default 0.5)."),
            new("wall_style", new EnumKind(["slab", "sprite_quads"]), false, "image (wall_set) only: default edge-wall geometry style for areas using this wall set — \"slab\" (default thickened walls with corner posts) or \"sprite_quads\" (thin zero-thickness double-sided cell-edge quads omitting slab sides and corner posts, ideal for alpha-clipped forest/foliage walls). Overridden by area.wall_style."),
            new("puppet", new TextKind(), false,
                "sheet only: optional path of a puppet-studio Catchlight .clm artifact inside this module (validated at load; live GPU-animated 3D figures use \"vdtm\" or a model asset with \"figure\": { \"kind\": \"rigged_glb\" }). "
                + "The sheet's frames stay the picture, the icon, and the billboard/fallback figure. Bake the sheet from the rig with `tales puppet export-sheet`."),
            new("vdtm", new TextKind(), false,
                "sheet only: path of an Engine Bone-Local VDTM descriptor (.vdtm, from `tales puppet orbit vdtm-engine`) inside this module. "
                + "Draws this figure live on the GPU with its 14-bone skinned `.vdtm.glb` mesh and calibrated orbit color/depth atlases (supporting dynamic 3D facing, tactical/overhead pitch, clip cross-fading and modular outfit/head swaps). "
                + "The sheet's frames stay the picture, the icon and the baked fallback."),
            new("wardrobe", new MapKind(new TextKind(), new ListKind(new TextKind())), false,
                "sheet with \"puppet\"/\"vdtm\", or \"parahuman\" model: the figure's wardrobe params and their choices in order, for example { \"outfit\": [\"leather\", \"plate\", \"robe\"], \"head\": [\"elder\", \"braided\"] }. "
                + "Wearing a param's nth choice sets the puppet param to n (or selects the matching VDTM/Parahuman wardrobe override); 0 is the figure's own (no outfit, the base recipe). "
                + "A character's look and the item figures' wears name choices from it. `tales puppet export-sheet` writes it from a puppet-studio wardrobe."),
            new("figure", FigureFieldKind, false,
                "model (required) or directional_stills sheet: how the asset stands as a figure. \"kind\" names the figure renderer that draws it (see `tales schema renderers`): \"rigged_glb\" draws a skinned glTF animated by the Engine, and \"parahuman\" builds a full-framerate CharacterBody via Engine ICharactersService from a parahuman/1 JSON recipe and a declared \"parahuman_bundle\" (or inline \"bundle\"). "
                + "It stands \"height\" cells tall from its lowest point (optional for parahuman, defaulting to body height), turned \"facing\" degrees about +Y so it looks along +Z; \"clips\" maps the figure's animations (idle, walk, work, talk, sit, hold_lantern, attack, cast, hit, die, or any an action names) to the glTF/clip-pack animations they play; "
                + "\"sockets\" names the skin joints that equipment, attachments and effects are held on (hand_r, hand_l, head, back — defaulting to Mixamo joints on parahuman), with a grip offset in the joint's space. An animation with no entry plays the animation of the same name when there is one."),
            new("tags", new ListKind(new TextKind()), false, "Words that say what the art is meant for, so pickers can offer it: \"portrait\" puts it in the portrait chooser. They don't limit where it can be used."),
            new("portrait_states", new MapKind(new TextKind(), new ReferenceKind("asset", "picture")), false,
                "image or sheet only: optional dynamic portrait variants keyed by state or condition ID (such as \"hurt\", \"critical\", \"dead\", \"speaking\", \"guarding\", \"poisoned\"). Resolved automatically from live campaign and combat state with fallback to this base portrait."),
            new("wardrobe_portraits", new MapKind(new TextKind(), new ReferenceKind("asset", "picture")), false,
                "image or sheet only: optional wardrobe-synced base portrait overrides keyed by \"param=choice\" (for example { \"outfit=scale_mail\": \"art:knight_scale\", \"head=braided\": \"art:knight_braided\" })."),
            new("pictures", new MapKind(new TextKind(), new ReferenceKind("asset", "cube_picture")), false,
                "cube_object only: the image each picture of the model shows, by the name its voxel model gives it (\"shows\", or the picture's own name), for example { \"wine\": \"wine_label\" }. "
                + "Needed for every picture in the file. Each is stretched over its cubes, which keep their part of it when the object breaks. Give the images \"sampling\": \"linear\" unless they are pixel art, and fill transparent areas: they are drawn opaque. "
                + "For the same object with other pictures, add a second asset with the same file and its own pictures."),
        ],
        """
        {
          "type": "asset",
          "id": "skeleton",
          "media": "sheet",
          "file": "sprites/skeleton.png",
          "frame_size": [32, 48],
          "faces": "right",
          "height": 0.8,
          "animations": { "idle": { "frames": [0, 1, 2, 1], "fps": 4 }, "attack": { "frames": [3, 4, 5], "fps": 8, "loop": false } }
        }
        """);

    internal static readonly ObjectKind TilemapFieldKind = new(
    [
        new("tileset", new ReferenceKind("tileset"), true, "The tileset definition that maps glyph characters to tile frames and auto-tiling rules."),
        new("layers", new ListKind(new ListKind(new TextKind())), false, "One or more inline 2D character grids (layers[0] is ground; later layers are transparent overlays where spaces ' ' are empty). Provide either layers or layers_file."),
        new("layers_file", new TextKind(), false, "Optional module-relative compact tilemap file (.rtmap RTMAP01 binary/gzip or plain UTF-8 text layers separated by blank lines/---) in place of inline layers."),
        new("size", new ListKind(new IntegerKind(), 2), false, "Optional [width, height] dimensions for layers_file tilemaps (validated against the loaded file and used for bounds checks)."),
        new("roof_layer", new IntegerKind(), false, "Optional 0-based index into layers[] designating the visual-only overhead roof overlay layer (must be >= 1; never affects passability, movement cost, or line of sight; cut away over any area.roofs[] footprint the party stands inside)."),
        new("zoom", new NumberKind(), false, "Optional vertical tile span shown by the overhead camera (for example 11 for a local scrolling town view; omit to auto-fit the area)."),
    ]);

    internal static readonly ListKind AreaRoofsFieldKind = new(new ObjectKind(
    [
        new("id", new TextKind(), true, "Unique local roof footprint ID within this area (for example \"inn\" or \"smithy\")."),
        new("rect", new ListKind(new IntegerKind(), 4), false, "Optional rectangular footprint [x, y, width, height] in tile coordinates."),
        new("cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional explicit list of [[x, y], ...] footprint cells (may be combined with rect for irregular buildings)."),
    ]));

    internal static readonly ListKind PartySpritesFieldKind = new(new ObjectKind(
    [
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression (for example \"campaign.var.transport == 'ship'\"). The first matching entry wins; omit for a default override."),
        new("sprite", new ReferenceKind("asset", "figure"), true, "Figure sheet asset drawn for the party token in overhead areas while this entry matches."),
    ]));

    internal static readonly ListKind StepEventsFieldKind = new(new ObjectKind(
    [
        new("every", new IntegerKind(), true, "Run this event whenever elapsed exploration steps is a positive multiple of this whole number."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; runs only while true."),
        new("event", new ReferenceKind("event"), true, "Event (or lowered scene) to run when the step interval matches."),
    ]));

    internal static readonly ListKind HudFieldKind = new(new ObjectKind(
    [
        new("id", new TextKind(), false, "Optional stable identifier for this HUD readout (defaults to hud_<index>)."),
        new("label", new TextKind(), true, "Short display label shown beside the value (for example \"Wind\", \"Moons\", or \"Food\")."),
        new("value", new ExpressionKind(null, Roots.Campaign | Roots.Area), true, "Expression evaluated live against campaign/area variables and rendered as text (number, text or boolean)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard; the readout is shown only while this holds."),
        new("slot", new EnumKind(["top", "context"]), false, "Where the UI places this readout: \"context\" (default, in the bottom-right context panel) or \"top\" (in the top status strip)."),
    ]));

    internal static readonly ListKind ActionsFieldKind = new(new ObjectKind(
    [
        new("id", new TextKind(), true, "Unique single-token action identifier invoked via `act <id>` or `<id>` (for example \"board\", \"disembark\", or \"meditate\")."),
        new("label", new TextKind(), true, "Short button label shown in the context panel (for example \"Board Ship\" or \"Meditate\")."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard; the action is offered and runnable only while this holds."),
        new("event", new ReferenceKind("event"), true, "Event (or lowered scene) run when the player invokes this action."),
    ]));

    internal static readonly ListKind CodexStepFieldKind = new(new ObjectKind(
    [
        new("text", new TextKind(), true, "Short objective description shown as a checklist item under this codex/quest entry."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional visibility guard; the step is shown only while this holds."),
        new("done", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional completion guard; marks the step checked ([x]) when true and open ([ ]) when false."),
    ]));

    internal static readonly ListKind CodexFieldKind = new(new ObjectKind(
    [
        new("id", new TextKind(), false, "Optional unique identifier for this codex entry (defaults to codex_<index>)."),
        new("category", new TextKind(), true, "Category grouping shown in the Codex/Journal drawer and `codex <category>` (for example \"Quests\", \"Words of Power\", \"Mantras\", or \"Clues\")."),
        new("title", new TextKind(), true, "Entry heading (for example \"Quest of the Avatar\" or \"Shadowlord of Falsehood\")."),
        new("text", new TextKind(), true, "Discovered note, quest summary, or lore text displayed when this entry's guard holds."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; the entry appears in the Codex/Journal only while this holds."),
        new("done", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional completion expression; when present (or when `steps` are declared), marks this entry as a trackable quest with status \"done\" when true and \"active\" when false."),
        new("steps", CodexStepFieldKind, false, "Optional checklist of sub-objectives under this entry, each with `text` and optional `when` and `done` boolean expressions."),
    ]));

    internal static readonly ObjectKind AreaTriggerReleaseFieldKind = new(
    [
        new("text", new TextKind(), false, "Optional narration emitted when weight is removed from a weighted pressure plate."),
        new("close", new TextKind(), false, "Optional area door ID to re-close when weight is removed (when omitted, any door opened by the trigger re-closes automatically)."),
        new("open_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional cells [x, y] in this area to open when weight is removed (works in both edge-wall and tilemap areas)."),
        new("close_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional cells [x, y] in this area to close when weight is removed (works in both edge-wall and tilemap areas)."),
        new("toggle_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional cells [x, y] in this area to toggle when weight is removed."),
        new("set_walls", new ListKind(Domains.FeaturesDomain.EdgeRewriteFieldKind), false, "Optional map edges to rewrite (by named edge/door ID or [x, y] + facing) when weight is removed."),
        new("set_tiles", new ListKind(Domains.FeaturesDomain.TileRewriteFieldKind), false, "Optional tilemap cells to mutate or restore when weight is removed."),
        new("set", new MapKind(new ReferenceKind("variable"), new ExpressionKind(null, Roots.Campaign | Roots.Area)), false, "Optional campaign or area variables to set when weight is removed."),
        new("event", new ReferenceKind("event"), false, "Optional event (or lowered scene) to run when weight is removed."),
    ]);

    internal static readonly ObjectKind AreaObjectOutcomeFieldKind = new(
    [
        new("text", new TextKind(), false, "Optional narration emitted when this outcome runs."),
        new("set", new MapKind(new ReferenceKind("variable"), new ExpressionKind(null, Roots.Campaign | Roots.Area)), false, "Optional campaign or area variables to set."),
        new("open", new TextKind(), false, "Optional area door ID to unlock and open."),
        new("open_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional wall/barrier cells [x, y] in this area to open (works in both edge-wall and tilemap areas)."),
        new("close_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional cells [x, y] in this area to close (works in both edge-wall and tilemap areas)."),
        new("set_walls", new ListKind(Domains.FeaturesDomain.EdgeRewriteFieldKind), false, "Optional map edges to rewrite (by named edge/door ID or [x, y] + facing)."),
        new("set_tiles", new ListKind(Domains.FeaturesDomain.TileRewriteFieldKind), false, "Optional tilemap cells to mutate or restore."),
        new("give", new ReferenceKind("item"), false, "Optional item to grant to the party."),
        new("give_count", new IntegerKind(), false, "Number of copies of give to grant (>= 1, defaults to 1)."),
        new("take", new ReferenceKind("item"), false, "Optional item to take from the party."),
        new("event", new ReferenceKind("event"), false, "Optional event (or lowered scene) to run."),
    ]);

    internal static readonly ListKind AreaObjectsFieldKind = new(new ObjectKind(
    [
        new("id", new TextKind(), true, "Object identifier, unique within this area (for example \"healer_oak\" or \"guild_board\")."),
        new("kind", new TextKind(), false, "Optional logical piece/object archetype ID (for example \"sapling\", \"crate\", or \"boulder\") exposed to board queries, recipes, and scripts (defaults to id)."),
        new("name", new TextKind(), true, "Player-facing object name (for example \"Healer's Oak\")."),
        new("at", new ListKind(new IntegerKind(), 2), true, "Map cell [x, y] where this object sits (top-left anchor for multi-cell footprints)."),
        new("pos", new ListKind(new NumberKind(), 3), false, "Optional exact continuous 3D world base position [x, y, z] in Tales coordinates (X east, Y south, Z up); used instead of grid ground height in continuous areas so multi-level objects keep their true floor."),
        new("radius", new NumberKind(), false, "Optional continuous 3D horizontal half-extent radius in world units (> 0; default 0.45)."),
        new("height", new NumberKind(), false, "Optional continuous 3D vertical height in world units (> 0; default 0.9)."),
        new("footprint", new ListKind(new IntegerKind(), 2), false, "Optional grid footprint [width, height] in cells (default [1, 1], spanning [x..x+w-1, y..y+h-1])."),
        new("blocking", new BooleanKind(), false, "Whether this object occupies its cells and blocks party and actor movement (defaults to area.board.objects_block, which defaults to false)."),
        new("aliases", new ListKind(new TextKind()), false, "Additional noun phrases matched by the verb-noun parser (for example [\"oak\", \"tree\", \"nest\"])."),
        Shared.Tags,
        new("conditions", new ListKind(new ReferenceKind("condition")), false, "Optional initial active conditions on this object when the area starts (for example [\"burning\"] or [\"soaked\"])."),
        new("facing", new EnumKind(["north", "east", "south", "west"]), false, "Optional facing hint."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; this object is visible and interactable only while true."),
        new("description", new TextKind(), false, "Default narration for `look at <object>` / `examine <object>` when no explicit `look` verb rule overrides it."),
        new("sprite", new ReferenceKind("asset", "figure"), false, "Optional visual figure or image sprite rendered on this cell."),
        new("animation", new TextKind(), false, "Optional named sheet animation clip to play on this object's billboard sprite (defaults to \"idle\", else the sheet's first animation, else static frame 0)."),
        new("loop", new BooleanKind(), false, "Optional loop override for this object's billboard sprite animation (true to loop, false for one-shot; defaults to the clip's own \"loop\")."),
        new("surface_y", new NumberKind(), false, "Optional tabletop or counter surface height in metres above cell ground (for example 0.78 for a counter or 0.85 for an anvil); floor items placed on this cell rest on top of it."),
        new("surface_slots", new ListKind(new ListKind(new NumberKind(), 2)), false, "Optional list of [dx, dz] cell-centre offsets (in cells) where tabletop items are arranged on this surface."),
        new("locked", new BooleanKind(), false, "Optional initial lock state for chests, cabinets, or sealed objects."),
        new("lit", new BooleanKind(), false, "Optional initial lit/burning state (for example torches, braziers, campfires)."),
        new("hidden", new BooleanKind(), false, "If true, this object is concealed until revealed by a spell or search."),
        new("movable", new BooleanKind(), false, "Whether move_object (telekinesis) may move this object (default true)."),
        new("owner", new TextKind(), false, "Optional owner of this world object: \"party\", \"none\", \"character:<id>\", or \"faction:<id>\"."),
        new("theft_policy", new EnumKind(["allow", "refuse"]), false, "Policy when taking items from this owned object: \"allow\" (default: moves the item and emits a TheftFact / runs on_theft) or \"refuse\" (blocks taking and emits TheftFact + RefusedFact)."),
        new("on_theft", new ReferenceKind("event"), false, "Optional event run when the party takes (or attempts to take) from this owned object."),
        new("container", new ObjectKind(
        [
            new("spaces", new IntegerKind(), false, "Maximum number of item copies this container object holds (default 16)."),
            new("max_weight", new NumberKind(), false, "Optional maximum combined item weight this container holds."),
            new("sealed", new BooleanKind(), false, "If true, blocks systemic stimulus transmission across this container boundary unless overridden by transmits or systemic.transmit (default false)."),
            new("transmits", new ListKind(new ReferenceKind("stimulus")), false, "Optional allowlist of stimuli permitted to cross this container boundary."),
            new("blocks_stimuli", new ListKind(new ReferenceKind("stimulus")), false, "Optional denylist of stimuli blocked from crossing this container boundary."),
            new("exposed_contents", new BooleanKind(), false, "If true, external stimuli delivered directly to this container object also propagate to its contents (subject to sealed/transmits/blocks_stimuli and systemic.transmit; default false)."),
        ]), false, "Optional container capacity turning this object into a persistent item container."),
        new("items", new ListKind(new ReferenceKind("item")), false, "Optional initial item definitions stored inside this container object."),
        new("loot_table", new ReferenceKind("loot-table"), false, "Optional loot-table deterministically rolled into this container object's initial items and balances when first inspected or opened."),
        new("balances", new MapKind(new SharedIdKind("currency"), new NumberKind()), false, "Money in it at the start, by currency, for example { \"gold\": 40 }. A character's service can keep its till here, and give_currency, take_currency and balance_at() reach it."),
        new("trap", new ObjectKind(
        [
            new("damage", new TextKind(), false, "Damage expression rolled when the trap springs (default \"1d6\")."),
            new("track", new ReferenceKind("track"), false, "Optional track lowered by trap damage."),
            new("text", new TextKind(), false, "Optional narration when the trap springs."),
            new("disarm_dc", new IntegerKind(), false, "Optional disarm difficulty hint."),
        ]), false, "Optional initial trap on this object."),
        new("states", new MapKind(new TextKind(), new TextKind()), false, "Optional initial key/value states on this object."),
        new("behaviors", BehaviorAttachmentKinds.List, false, "Optional reusable module behaviors attached to this object, in dispatch order: [{ \"id\": \"<module>:<behavior>\", \"config\": { ... } }]. Each behavior is declared in its module's scripts.behaviors (`tales module inspect <module>`), its config is checked against that declaration, and each attachment keeps its own state and timers. A verb aimed at the object reaches its behaviors before the object's verb rules."),
        new("verbs", new ListKind(new ObjectKind(
        [
            new("verb", new TextKind(), true, "Canonical lowercase verb (for example \"look\", \"climb\", \"throw\", \"use\", \"give\", \"cast\", \"pick\", \"force\", \"open\", \"take\", \"read\", \"sneak\")."),
            new("aliases", new ListKind(new TextKind()), false, "Extra verb synonyms matched to this rule (for example [\"scale\", \"ascend\"] or [\"pry\", \"smash\"])."),
            new("label", new TextKind(), false, "Optional short UI chip label (defaults to verb + object name)."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; this verb rule applies only while true."),
            new("once", new BooleanKind(), false, "If true, runs only once (for check-gated rules, consumed only on success so failed attempts can be retried after practicing)."),
            new("requires_item", new ReferenceKind("item"), false, "Optional item required in party inventory (matched by <item> in `throw <item> at <obj>`, `use <item> on <obj>`, `give <item> to <obj>`)."),
            new("consume_item", new BooleanKind(), false, "If true (requires requires_item), consumes one copy of requires_item when the verb executes."),
            new("missing_item_text", new TextKind(), false, "Optional narration/hint shown when requires_item is not carried."),
            new("requires_spell", new ReferenceKind("spell"), false, "Optional spell required for `cast <spell> at <obj>`; verifies known/prepared/cost, spends spell cost, and practices spell.skill."),
            new("check", new ReferenceKind("check"), false, "Optional skill/stat check resolved on the active party (with practice-based skill progression)."),
            new("text", new TextKind(), false, "Optional narration emitted when the verb runs (before check if check is present)."),
            new("set", new MapKind(new ReferenceKind("variable"), new ExpressionKind(null, Roots.Campaign | Roots.Area)), false, "Optional campaign or area variables to set (when check is omitted)."),
            new("open", new TextKind(), false, "Optional area door ID to unlock and open (when check is omitted)."),
            new("open_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional wall/barrier cells [x, y] to open (when check is omitted)."),
            new("close_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional cells [x, y] to close (when check is omitted)."),
            new("set_walls", new ListKind(Domains.FeaturesDomain.EdgeRewriteFieldKind), false, "Optional map edges to rewrite (by named edge/door ID or [x, y] + facing, when check is omitted)."),
            new("set_tiles", new ListKind(Domains.FeaturesDomain.TileRewriteFieldKind), false, "Optional tilemap cells to mutate or restore (when check is omitted)."),
            new("give", new ReferenceKind("item"), false, "Optional item to grant to the party (when check is omitted)."),
            new("give_count", new IntegerKind(), false, "Number of copies of give to grant (>= 1, defaults to 1)."),
            new("take", new ReferenceKind("item"), false, "Optional item to take from the party (when check is omitted)."),
            new("event", new ReferenceKind("event"), false, "Optional event (or lowered scene) to run (when check is omitted)."),
            new("script", new BooleanKind(), false, "If true, marks this verb as handled by an area.object_verb script hook so it surfaces in UI/look hints without needing a per-object event."),
            new("on_success", AreaObjectOutcomeFieldKind, false, "Outcome run when check succeeds."),
            new("on_failure", AreaObjectOutcomeFieldKind, false, "Outcome run when check fails."),
        ])), false, "Declarative verb rules for interacting with this object via natural phrases."),
    ]));

    internal static readonly ListKind AreaTriggersFieldKind = new(new ObjectKind(
    [
        new("id", new TextKind(), false, "Optional trigger identifier."),
        new("at", new ListKind(new IntegerKind(), 2), true, "Floor cell [x, y] where stepping, weighting, or interacting activates this trigger."),
        new("facing", new EnumKind(["north", "east", "south", "west"]), false, "Optional facing guard; activates only while the party faces this direction."),
        new("interact", new BooleanKind(), false, "If true, this trigger activates on explicit face interaction (`read`, `press`, `pull`, `examine`, `interact`, or `search`) instead of automatically on stepping onto the cell."),
        new("weight_triggered", new BooleanKind(), false, "If true, this trigger is a weighted pressure plate that stays depressed while the party, an actor, a tactical body other than the party, or at least one floor item rests on [x, y], and releases when weight is removed."),
        new("requires_item", new ReferenceKind("item"), false, "Optional item required in party inventory to activate this trigger (for example a keyhole, gem socket, or altar niche)."),
        new("consume_item", new BooleanKind(), false, "If true (requires requires_item), consumes one copy of requires_item when the trigger activates."),
        new("missing_item_text", new TextKind(), false, "Optional refusal narration shown when requires_item is missing from party inventory."),
        new("label", new TextKind(), false, "Optional short player-facing action label shown in `look` and the Context panel when interact is true (for example \"Read Sign\", \"Pull Lever\", or \"Insert Iron Key\")."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; activates only while true."),
        new("once", new BooleanKind(), false, "If true (the default for non-weighted triggers), activates only once."),
        new("text", new TextKind(), false, "Optional narration emitted when the trigger activates."),
        new("open", new TextKind(), false, "Optional area door ID to unlock and open when activated."),
        new("open_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional wall/barrier cells [x, y] in this area to open when activated (works in both edge-wall and tilemap areas)."),
        new("close_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional cells [x, y] in this area to close when activated (works in both edge-wall and tilemap areas)."),
        new("toggle_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional cells [x, y] in this area to toggle between open and closed when activated."),
        new("set_walls", new ListKind(Domains.FeaturesDomain.EdgeRewriteFieldKind), false, "Optional map edges to rewrite directly (by named edge/door ID or [x, y] + facing) when activated."),
        new("set_tiles", new ListKind(Domains.FeaturesDomain.TileRewriteFieldKind), false, "Optional tilemap cells to mutate or restore when activated."),
        new("set", new MapKind(new ReferenceKind("variable"), new ExpressionKind(null, Roots.Campaign | Roots.Area)), false, "Optional campaign or area variables to set when activated."),
        new("event", new ReferenceKind("event"), false, "Optional event (or lowered scene) to run when activated."),
        new("on_release", AreaTriggerReleaseFieldKind, false, "Optional effects run when weight is removed from a weight_triggered pressure plate (if omitted, doors/cells opened by the plate revert automatically)."),
    ]));

    internal static readonly ListKind AreaFloorItemsFieldKind = new(new ObjectKind(
    [
        new("at", new ListKind(new IntegerKind(), 2), true, "Floor cell [x, y] where this item stack starts resting."),
        new("item", new ReferenceKind("item"), true, "Item definition resting on the floor."),
        new("count", new IntegerKind(), false, "Number of copies in this floor stack (>= 1, defaults to 1)."),
        new("identified", new BooleanKind(), false, "Whether the item starts identified (defaults to true)."),
        new("owner", new TextKind(), false, "Optional owner of this floor item stack: \"party\", \"none\", \"character:<id>\", or \"faction:<id>\"."),
    ]));

    internal static readonly ObjectKind CellPitFieldKind = new(
    [
        new("to_area", new ReferenceKind("area"), false, "Destination area to drop into (defaults to this same area)."),
        new("to_at", new ListKind(new IntegerKind(), 2), false, "Destination cell [x, y] in to_area (defaults to the pit's own [x, y]). Mutually exclusive with to_entry."),
        new("to_entry", new TextKind(), false, "Named entry point in to_area to drop into. Mutually exclusive with to_at."),
        new("damage", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional fall damage expression (for example \"1d6\") applied to each living party member."),
        new("damage_type", new TextKind(), false, "Optional damage type tag for fall damage (defaults to \"physical\")."),
        new("track", new ReferenceKind("track"), false, "Optional track reduced by fall damage (defaults to the ruleset's primary hit-point/combat track)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; the pit is open and active only while true (defaults to always open)."),
        new("text", new TextKind(), false, "Optional narration emitted when the party falls through the pit."),
    ]);

    private static readonly Field[] ClockModeFields =
    [
        new("mode", new EnumKind(["turn", "real_time", "stepped", "superhot"]), false, "\"turn\" (default: turn-based exploration), \"real_time\" (game time runs every frame), \"stepped\" (runs after each party command until free), or \"superhot\" (active-time mode: real-time clock runs only while the player moves, acts/animates, or holds pass_time, freezing while thinking)."),
        new("start_paused", new BooleanKind(), false, "In a real_time area: whether entering the area starts the clock paused (default false; resume with `resume` or Space)."),
        new("superhot", new BooleanKind(), false, "When true in a real_time area, starts with Superhot active-time mode enabled (toggleable at runtime via `superhot on|off|toggle`)."),
        new("superhot_action_ms", new IntegerKind(), false, "In Superhot active-time mode: deterministic simulation milliseconds advanced by each discrete gameplay command (move, take, interact) that does not already schedule a timed duration or continuous hold (default 500; 0 disables discrete action ticks)."),
    ];

    internal static readonly ObjectKind AreaClockFieldKind = new(ClockModeFields);

    internal static readonly ObjectKind CampaignClockFieldKind = new(
    [
        .. ClockModeFields,
        new("step_ms", new IntegerKind(), false, "The game clock's fixed step in milliseconds (>= 1, defaults to 20; pick one that divides 1000 so `wait 1s` lands on a step). Every clock step runs the registered domains' clock phases; results don't depend on how a host chunks time."),
        new("minutes_per_step", new NumberKind(), false, "Game minutes one exploration step takes in a turn-based area (>= 0, defaults to 1). Use 0 when the module advances time itself, for example from exploration.pass, so a step isn't counted twice."),
    ]);

    internal static readonly ObjectKind AreaVoxelProfileFieldKind = new(
    [
        new("shape", new EnumKind(Campaigns.AreaVoxels.ShapeNames), false, "\"open\" (the default), \"solid\" (rock from floor to ceiling, walled off on the map), \"slope\" (the floor climbs \"rise\" voxels toward \"rises\") or \"diagonal\" (a wall across the cell, its \"open\" half standing open)."),
        new("floor", new IntegerKind(), false, "The floor's height in voxels above the area's base. Defaults to 0."),
        new("ceiling", new IntegerKind(), false, "The ceiling's height in voxels above the area's base. Defaults to the area's \"ceiling\"."),
        new("rises", new EnumKind(Campaigns.Facings.Names), false, "slope only: the side the floor rises toward."),
        new("rise", new IntegerKind(), false, "slope only: how many voxels the floor climbs across the cell."),
        new("open", new EnumKind(Campaigns.AreaVoxels.CornerNames), false, "diagonal only: the corner the open half lies in."),
        new("walls", new TextKind(), false, "The surface this cell's walls wear, instead of the area's."),
        new("floors", new TextKind(), false, "The surface this cell's floor wears, instead of the area's."),
        new("ceilings", new TextKind(), false, "The surface this cell's ceiling wears, instead of the area's."),
        new("style", new TextKind(), false, "The style of the area's kit that dresses this cell's walls, floor and ceiling, instead of the area's. On a solid cell it dresses the walls the cell shows to the rooms about it, over their own style, and they wear this profile's \"walls\"."),
        new("theme", new TextKind(), false, "Named theme from the area's voxel kit(s) whose role style and optional surfaces dress this cell."),
        new("role", new TextKind(), false, "Role name within this cell's theme (or the area's default theme), such as \"hall\", \"atrium\", \"passage\", \"duct\", or \"pillar\". Defaults to \"pillar\" on solid cells when the theme defines one, else \"hall\"."),
        new("tileset", new ReferenceKind("voxel_tileset"), false, "Optional voxel_tileset definition supplying this cell's surfaces, ceiling height, and compiled kit style."),
        new("sky", new BooleanKind(), false, "When true (in an area with \"sky\"), omits the ceiling slab and ceiling dressing only on cells wearing this profile so mixed indoor/outdoor areas reveal the area skybox overhead while keeping solid ceilings indoors. Defaults to false."),
    ]);

    internal static readonly ObjectKind AreaVoxelBrushFieldKind = new(
    [
        new("shape", new EnumKind(Campaigns.AreaVoxels.DensityBrushShapes), true, "Brush shape: \"sphere\" (needs center and radius) or \"box\" (needs min and max)."),
        new("op", new EnumKind(Campaigns.AreaVoxels.DensityBrushOperations), true, "Signed-density operation: \"add\" (union), \"subtract\" (carve), \"smooth\" (blend toward neighbours), or \"paint\" (re-surface existing solid voxels)."),
        new("center", new ListKind(new NumberKind(), 3), false, "For sphere: center [x, y, z] in Tales world cells (east, south, up)."),
        new("radius", new NumberKind(), false, "For sphere: radius in world cells (> 0)."),
        new("min", new ListKind(new NumberKind(), 3), false, "For box: minimum corner [x, y, z] in Tales world cells (east, south, up)."),
        new("max", new ListKind(new NumberKind(), 3), false, "For box: maximum corner [x, y, z] in Tales world cells (east, south, up)."),
        new("surface", new TextKind(), false, "Surface ID from voxels.surfaces (required for \"add\" and \"paint\")."),
        new("strength", new NumberKind(), false, "Brush strength (> 0 and <= 1; defaults to 1). Used most noticeably by \"smooth\"."),
    ]);

    internal static readonly ObjectKind AreaVoxelBoxFieldKind = new(
    [
        new("min", new ListKind(new NumberKind(), 3), true, "The box's low corner [east, south, up] in cells' widths from the middle of the prop's cell at its floor. For a prop that hangs from the ceiling, up counts down from there."),
        new("max", new ListKind(new NumberKind(), 3), true, "The box's high corner [east, south, up]."),
        new("surface", new TextKind(), false, "The surface it is made of. Without one the box is cut out of those before it."),
        new("repeat", new ObjectKind(
        [
            new("by", new ListKind(new NumberKind(), 3), true, "The step [east, south, up] from each box to the next, in cells' widths."),
            new("times", new IntegerKind(), true, "How many boxes there are, with the first."),
        ]), false, "Stands the box more than once: a ladder's rungs, a crate's slats."),
    ]);

    internal static readonly ObjectKind AreaVoxelsFieldKind = new(
    [
        new("surfaces", new ReferenceKind("surface_set"), false, "The surface set the faces are textured from. Required unless \"tileset\" supplies one."),
        new("walls", new TextKind(), false, "The surface walls wear on their sides. Required unless \"tileset\" or \"theme\" supplies one."),
        new("floors", new TextKind(), false, "The surface floors wear on top. Required unless \"tileset\" or \"theme\" supplies one."),
        new("ceilings", new TextKind(), false, "The surface ceilings wear underneath. Defaults to the walls'."),
        new("inside", new TextKind(), false, "The surface of what walls and other solid parts are made of behind their faces, seen where a breakable area is broken open. Defaults to each part's own surface."),
        new("doors", new TextKind(), false, "The surface a closed door wears. Defaults to the walls'."),
        new("kit", new ReferenceKind("voxel_kit"), false, "The voxel kit whose styles dress the area in relief: panels, vents, pipes and frames made of voxels, laid by rules. Its pieces are drawn at the area's resolution times its detail, or at a whole fraction of it. Mutually exclusive with \"kits\"."),
        new("kits", new ListKind(new ReferenceKind("voxel_kit")), false, "Ordered list of voxel kits composed for this area (all must share one resolution; later kits override earlier pieces, materials, styles, and themes by name). Mutually exclusive with \"kit\"."),
        new("style", new TextKind(), false, "The style of the kit that dresses every cell whose profile names no other. Without one only those cells are dressed."),
        new("theme", new TextKind(), false, "Named theme from the area's voxel kit(s) whose role style and optional surfaces dress cells by default."),
        new("role", new TextKind(), false, "Default role within \"theme\" (for example \"hall\" or \"atrium\"). Defaults to \"hall\"."),
        new("tileset", new ReferenceKind("voxel_tileset"), false, "Compact grid-built voxel tileset supplying default surface_set, wall/floor/ceiling/door surfaces, ceiling height, door motion, and compiled kit style so classic grid map dungeons auto-populate with minimal JSON."),
        new("tilesets", new MapKind(new TextKind(), new ReferenceKind("voxel_tileset")), false, "Optional per-glyph voxel_tileset shorthand keyed by single characters used in \"cells\" (for example { \"C\": \"cave_tileset\" }) to mix biomes cleanly without writing full profile objects."),
        new("pieces", new ListKind(new ObjectKind(
        [
            new("id", new TextKind(), true, "The piece's name in this area, for scripts."),
            new("piece", new TextKind(), true, "The kit's piece."),
            new("at", new ListKind(new IntegerKind(), 2), true, "The cell [x, y] whose wall it is on."),
            new("wall", new EnumKind(Campaigns.Facings.Names), true, "The side of the cell the wall is on."),
            new("height", new IntegerKind(), false, "Its lowest row, in the kit's voxels above the floor. Defaults to 0."),
            new("on_break", new ReferenceKind("event"), false, "The event that runs once when more than half of the piece is shot away or has fallen. In a breakable area, as the game shows it."),
        ])), false, "Single pieces of the kit put on walls by hand. Each stands free: no insert and no rib of the style goes where it hangs, and bands end at it. set_voxel_piece changes one in play."),
        new("cell_size", new NumberKind(), false, "Metres across one cell, which turns eye_height and the surfaces' sizes into cells: 3 (the default) for classic dungeon proportions, 4.8 for a company-sized cell. Figures stay as tall as their \"height\" in cells."),
        new("resolution", new IntegerKind(), false, "Voxels across one cell. Defaults to 8. Heights (floor, ceiling, rise, door_height) are in voxels."),
        new("detail", new IntegerKind(), false, "Splits every authored voxel into this many a side, for finer cubes. Defaults to 1. Heights, wall_thickness and radius_voxels stay in authored voxels, so changing it restates nothing."),
        new("ceiling", new IntegerKind(), false, "The ceiling's height in voxels above the area's base. Defaults to resolution, a cube."),
        new("eye_height", new NumberKind(), false, "The first-person eye above the floor, in metres. Defaults to half a cell."),
        new("wall_thickness", new IntegerKind(), false, "Voxels an edge wall on the map reaches into each cell it bounds. Defaults to 1."),
        new("door_height", new IntegerKind(), false, "Voxels a door stands; wall fills above it. Defaults to three quarters of the ceiling. An opened door stands as an arch."),
        new("door_motion", new EnumKind(["swing", "slide", "lift", "none"]), false, "How voxel map doors animate when opened: \"swing\" (default: hinged 90° swing into the jamb), \"slide\" (slides into the adjacent wall pocket), \"lift\" (rises into the wall over it), or \"none\" (hides when open). Doors can also be driven directly from TypeScript via tween_object."),
        new("surface_mode", new EnumKind(Campaigns.AreaVoxels.SurfaceModeNames), false, "Default voxel surfacing mode for the area: \"greedy_cubes\" (default crisp cube faces), \"dual_contouring\" (reconstructed smooth/sharp surfaces that preserve corners and support density sculpting), or \"marching_cubes\". Individual surfaces in the surface_set can override their own surface_mode to mix crisp architecture with organic rock."),
        new("vertex_occlusion", new NumberKind(), false, "Ambient vertex occlusion strength on reconstructed voxel surfaces (0..1; defaults to 0, off)."),
        new("brushes", new ListKind(AreaVoxelBrushFieldKind), false, "Static signed-density brushes (sphere or box add/subtract/smooth/paint) applied in order over the area's voxels on load to sculpt organic caves, rounded arches, mounds, and surface blends."),
        new("profiles", new MapKind(new TextKind(), AreaVoxelProfileFieldKind), false, "Cell profiles by the one character that marks them in \"cells\": raised or sunken floors, slopes, diagonals, solid rock and other surfaces."),
        new("cells", new ListKind(new TextKind()), false, "A row of characters for each row of the map, one for each cell: a profile's character, or '.' for a plain cell. Without it every cell is plain."),
        new("breakable", new BooleanKind(), false, "Whether walls, pillars and props stop bodies and shots as the voxels they are, so a hole is a way through, and whatever loses its last hold on the floor falls as a body and lies where it lands. Floors, ceilings and the area's outer cells stay. Needs surface_mode \"greedy_cubes\". Defaults to false."),
        new("prop_sets", new ListKind(new ReferenceKind("prop_set")), false, "Reusable tagged prop_set catalogs available to this area (later sets override earlier prop IDs). Entries in \"props\" can reference them by \"prop\" ID without duplicating prop_shapes."),
        new("prop_shapes", new MapKind(new TextKind(), new ListKind(AreaVoxelBoxFieldKind)), false, "Props made of voxels, by name: boxes laid over each other in order. Sizes are in cells' widths, so they hold at any resolution."),
        new("prop_lights", new MapKind(new TextKind(), Domains.VoxelKitDomain.PropLightKind), false, "The light each prop of a shape gives, by the shape's name in prop_shapes. It goes out for good once more than half of the prop is shot away or has fallen. set_light reaches it by its name in lights(): \"lantern:3,4\" is the lantern in the cell [3, 4]."),
        new("props", new ListKind(new ObjectKind(
        [
            new("id", new TextKind(), false, "Optional unique identifier within this area (for scripts, saves, and on_break when placing a prop_set entry)."),
            new("shape", new TextKind(), false, "The prop's name in this area's inline prop_shapes. Give either \"shape\" or \"prop\"."),
            new("prop", new TextKind(), false, "Prop ID from area.voxels.prop_sets (or from \"set\"). Resolves shapes, breakable cube_object furniture, or static .glb mesh props cleanly. Give either \"shape\" or \"prop\"."),
            new("set", new ReferenceKind("prop_set"), false, "Optional explicit prop_set definition for \"prop\" (overrides searching area.voxels.prop_sets)."),
            new("at", new ListKind(new IntegerKind(), 2), true, "The cell it stands in, on its floor."),
            new("turn", new IntegerKind(), false, "Quarter turns clockwise. Defaults to 0."),
            new("yaw", new NumberKind(), false, "Optional clockwise yaw in degrees (for cube_object and mesh prop_set entries; snapped to quarter turns for shapes when turn is omitted)."),
            new("scale", new NumberKind(), false, "Optional uniform scale override (> 0) for cube_object or mesh prop_set entries."),
            new("offset", new ListKind(new NumberKind(), 3), false, "Optional local [east, south, up] offset override in world units for cube_object or mesh prop_set entries."),
            new("materials", new MapKind(new TextKind(), new TextKind()), false, "Optional material remap override for cube_object prop_set entries."),
            new("loose", new BooleanKind(), false, "Optional loose override for cube_object prop_set entries."),
            new("breakable", new BooleanKind(), false, "Optional breakable override for shapes or cube_object prop_set entries (ignored on static mesh props)."),
            new("solid", new BooleanKind(), false, "Optional solid collision override for static mesh prop_set entries (defaults to the prop_set entry's solid setting, which defaults to true)."),
            new("collider", new ListKind(new NumberKind(), 3), false, "Optional [width, depth, height] solid collider box in cells (before scale; defaults to the prop_set entry's collider or [0.6, 0.6, 0.8]) for static mesh prop_set entries."),
            new("anchor", new EnumKind(["floor", "ceiling"]), false, "\"floor\" (the default) stands the prop on its cell's floor; \"ceiling\" hangs it from the cell's ceiling, and its boxes' heights count down from there."),
            new("on_break", new ReferenceKind("event"), false, "The event that runs once when more than half of the prop is shot away or has fallen, such as a treasure event with what was in it. In a breakable area, as the game shows it."),
        ])), false, "Where the area's voxel props stand (referencing either inline prop_shapes via \"shape\" or reusable prop_set entries via \"prop\")."),
        new("objects", new ListKind(new ObjectKind(
        [
            new("id", new TextKind(), false, "Optional unique identifier within this area (for scripts, saves, and on_break; defaults to \"<object>@<index>\")."),
            new("object", new ReferenceKind("asset", "cube_object"), true, "Cube object asset (media: \"cube_object\", a packed .cubeobject file produced by `rusty asset cube-objects`)."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Map cell [x, y] to stand on its floor (centre of the cell plus optional offset). Give either \"at\" or \"pos\"."),
            new("pos", new ListKind(new NumberKind(), 3), false, "Exact 3D world position [x, y, z] in Tales coordinates (X east, Y south, Z up) where the object's origin sits. Give either \"at\" or \"pos\"."),
            new("offset", new ListKind(new NumberKind(), 3), false, "Optional local [east, south, up] offset in world units added to \"at\" or \"pos\" (default [0, 0, 0])."),
            new("yaw", new NumberKind(), false, "Optional clockwise yaw around up in degrees (default 0)."),
            new("scale", new NumberKind(), false, "Optional uniform scale multiplier (> 0; default 1)."),
            new("loose", new BooleanKind(), false, "If true, starts awake/unheld so it drops under gravity instead of sleeping on its support (default false)."),
            new("breakable", new BooleanKind(), false, "Whether knocks, shots, blasts, and fire can break this object (default true; false spares it from knocks)."),
            new("materials", new MapKind(new TextKind(), new TextKind()), false, "Optional per-placement remap from the .cubeobject's surface names to surface names in the area's surface_set (for example { \"oak\": \"dark_oak\" })."),
            new("on_break", new ReferenceKind("event"), false, "Optional event run once when more than half of the object's cubes are gone (destroyed or broken off)."),
        ])), false, "Small-cube 3D furniture and breakable objects (.cubeobject assets) placed in this voxel area, alongside prop_shapes."),
        new("meshes", new ListKind(new ObjectKind(
        [
            new("id", new TextKind(), false, "Optional identifier within this area."),
            new("mesh", new ReferenceKind("asset", "mesh"), true, "Static binary glTF .glb mesh asset (media: \"mesh\"). Non-breakable static prop, distinct from interactable pickups."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Map cell [x, y] to stand on its floor (or hang from ceiling with anchor: \"ceiling\"). Give either \"at\" or \"pos\"."),
            new("pos", new ListKind(new NumberKind(), 3), false, "Exact 3D world position [x, y, z] in Tales coordinates (X east, Y south, Z up). Give either \"at\" or \"pos\"."),
            new("offset", new ListKind(new NumberKind(), 3), false, "Optional local [east, south, up] offset in world units (default [0, 0, 0])."),
            new("yaw", new NumberKind(), false, "Optional clockwise yaw around up in degrees (default 0)."),
            new("scale", new NumberKind(), false, "Optional uniform scale multiplier (> 0; default 1)."),
            new("solid", new BooleanKind(), false, "Whether this static mesh prop blocks movement and shots through the spatial collision session (default true; set false for decorative pass-through props)."),
            new("collider", new ListKind(new NumberKind(), 3), false, "Optional [width, depth, height] solid collider box in cells (before scale; default [0.6, 0.6, 0.8], rotated by yaw)."),
            new("anchor", new EnumKind(["floor", "ceiling"]), false, "\"floor\" (default) or \"ceiling\" when placed with \"at\"."),
        ])), false, "Static non-breakable .glb mesh props placed in this voxel area."),
    ]);

    internal static readonly ObjectKind TerrainPageGridFieldKind = new(
    [
        new("tile_size", new IntegerKind(), true, "Logical sample width and height of each page tile in pixels (for example 512)."),
        new("grid", new ListKind(new IntegerKind(), 2), true, "Page grid dimensions [pages_x, pages_y] across west-to-east and north-to-south (for example [8, 8])."),
        new("pattern", new TextKind(), true, "Module-relative PNG path template containing {x} and {y} placeholders (for example \"terrain/heights/h_{x}_{y}.png\")."),
        new("apron", new IntegerKind(), false, "Optional overlapping border pixel count on each page (>= 0; defaults to 0). Supports tile_size x tile_size (apron 0), (tile_size + apron) trailing-overlap, or (tile_size + 2 * apron) symmetric-apron PNG tiles."),
        new("cache_pages", new IntegerKind(), false, "Optional maximum number of decoded pages kept in the thread-safe LRU cache (default 64)."),
    ]);

    internal static readonly ObjectKind AreaTerrainFieldKind = new(
    [
        new("surfaces", new ReferenceKind("surface_set"), true, "The surface set the grounds are textured from."),
        new("cell_size", new NumberKind(), false, "Metres across one map cell. Defaults to 4. Heights, eye_height, the surfaces' sizes and the vegetation are in metres."),
        new("size", new ListKind(new IntegerKind(), 2), false, "[width, depth] in cells the height and ground maps stretch over, from the area's north-west corner. Defaults to the map's size; a world that isn't a grid gives it in its own units."),
        new("eye_height", new NumberKind(), false, "The first-person eye above the ground, in metres. Defaults to 1.6."),
        new("heights", new ObjectKind(
        [
            new("image", new ReferenceKind("asset", "map"), false, "Single-image height map stretched over the whole map, its first column on the west edge and last on the east, rows north to south. A pixel's level is its red channel, with green as finer steps of 1/256. Give either image or pages."),
            new("pages", TerrainPageGridFieldKind, false, "Paged height map tile grid decoded on demand with an LRU cache (alternative to image for continent-scale terrains). Give either image or pages."),
            new("low", new NumberKind(), false, "The height in metres of level 0 (black). Defaults to 0."),
            new("high", new NumberKind(), true, "The height in metres of level 1 (white)."),
        ]), true, "The ground's height over the map."),
        new("grounds", new ListKind(new ObjectKind(
        [
            new("id", new TextKind(), true, "The ground's name, which vegetation names to grow on it."),
            new("surface", new TextKind(), true, "The surface of the surface set it is drawn with."),
            new("key", new TextKind(), false, "#rgb or #rrggbb marking it on the ground map; each pixel is the ground whose key is nearest its colour. Needed with a ground_map or ground_map_pages."),
            new("projection", new EnumKind(["planar", "triplanar"]), false, "Optional UV projection override: \"planar\" (default) or \"triplanar\" for steep cliff faces without vertical UV streaking."),
            new("triplanar_sharpness", new NumberKind(), false, "Optional triplanar blend exponent (>= 1; defaults to 4 when projection is \"triplanar\")."),
            new("bump_strength", new NumberKind(), false, "Optional normal/bump modulation strength (>= 0; defaults to 1)."),
        ])), true, "The grounds covering the terrain, at most 32. Without a ground_map or ground_map_pages the first covers it all."),
        new("ground_map", new ReferenceKind("asset", "map"), false, "Which ground lies where: an image stretched over the map as the height map is, coloured with the grounds' keys. Grounds blend where they meet."),
        new("ground_map_pages", TerrainPageGridFieldKind, false, "Paged ground map tile grid decoded on demand with an LRU cache (alternative to ground_map for continent-scale terrains)."),
        new("sharpness", new NumberKind(), false, "How sharply grounds meet, 1 or more: 1 blends them across a whole sample, higher narrows each edge. Defaults to 4."),
        new("triplanar_slope", new NumberKind(), false, "Optional normal.y slope threshold (0..1, e.g. 0.75) enabling triplanar cliff projection across steep terrain faces without stretching planar ground textures."),
        new("blend", new EnumKind(["nearest", "bilinear"]), false, "How ground_map pixels convert into terrain layer weights: \"nearest\" (default) picks the closest pixel per sample, while \"bilinear\" samples the 4 surrounding ground_map pixels with bilinear weights for smooth, organic ground transitions on large outdoor heightfields."),
        new("vegetation", new ListKind(new ObjectKind(
        [
            new("id", new TextKind(), true, "The layer's name."),
            new("sprite", new ReferenceKind("asset", "plant"), true, "The picture each copy draws, standing upright on its bottom edge and turned to the camera."),
            new("height", new NumberKind(), true, "How tall a copy stands at scale 1, in metres; its width follows the picture."),
            new("density", new NumberKind(), false, "Copies scattered to the square metre over its grounds. Defaults to 0: only the placed copies."),
            new("grounds", new ListKind(new TextKind()), false, "The grounds it grows on. Defaults to all of them."),
            new("exclude_grounds", new ListKind(new TextKind()), false, "Optional ground IDs this vegetation layer must never grow on, subtracted from grounds (or from all grounds when grounds is omitted) — ideal for keeping trees off roads and water."),
            new("slope_limit", new NumberKind(), false, "The steepest ground it grows on, in degrees. Defaults to 35."),
            new("scale", new ListKind(new NumberKind(), 2), false, "[smallest, largest] scale of a scattered copy. Defaults to [1, 1]."),
            new("reach", new NumberKind(), false, "Metres from the party it is drawn to, fading out over the last quarter. Defaults to 120."),
            new("tint", new ListKind(new TextKind(), 2), false, "[#rrggbb, #rrggbb]: copies are tinted between the two. Defaults to white."),
            new("shadows", new BooleanKind(), false, "Whether copies cast shadows. Defaults to false."),
            new("placed", new ListKind(new ObjectKind(
            [
                new("at", new ListKind(new NumberKind(), 2), true, "[x, y] in cells from the map's north-west corner, fractions allowed (a cell's centre is [x + 0.5, y + 0.5]): the point it stands on."),
                new("yaw", new NumberKind(), false, "Degrees clockwise from north it is turned. Defaults to 0."),
                new("scale", new NumberKind(), false, "Its scale. Defaults to 1."),
            ])), false, "Copies placed by hand, standing on the ground wherever they are put, as well as any scattered."),
        ])), false, "What grows on the terrain: trees, bushes, grass."),
    ]);

    internal static readonly ObjectKind AreaSkyFieldKind = new(
    [
        new("color", new TextKind(), false, "Sky color as #rgb, #rrggbb or #rrggbbaa (for example \"#5ca4e8\"), drawn behind the world where no panorama is; setting sky on a first_person area omits the dungeon ceiling and renders an open sky. A sky needs a color or a panorama."),
        new("horizon", new TextKind(), false, "Optional haze color toward the horizon as #rgb, #rrggbb or #rrggbbaa (for example \"#c8e4ff\"), drawn by the Engine atmosphere."),
        new("panorama", new ReferenceKind("asset", "picture"), false, "Optional equirectangular sky panorama (an image asset) the Engine draws behind the world instead of the plain color."),
        new("light", new NumberKind(), false, "How strongly the sky itself lights the world from above (>= 0; defaults to 0, off)."),
        new("night", new ObjectKind(
        [
            new("color", new TextKind(), false, "Night sky color as #rgb or #rrggbb."),
            new("panorama", new ReferenceKind("asset", "picture"), false, "Night sky panorama, blended with the day panorama; needs the sky's own panorama."),
        ]), false, "Optional night sky the Engine blends to as the area's timed sun sets (see lighting.sun.time); give a color, a panorama or both."),
        new("when", new ListKind(new ObjectKind(
        [
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), true, "Guard expression; first matching entry overrides the sky and optional horizon color."),
            new("color", new TextKind(), true, "Sky zenith color as #rgb, #rrggbb or #rrggbbaa."),
            new("horizon", new TextKind(), false, "Optional horizon band color as #rgb, #rrggbb or #rrggbbaa."),
        ])), false, "Optional conditional sky overrides evaluated live (for example day, dusk, and night skies)."),
    ]);

    internal static readonly ObjectKind AreaExitSideKind = new(
    [
        new("area", new ReferenceKind("area"), true, "Target area crossed into when stepping past this border."),
        new("preserve", new BooleanKind(), false, "If true (the default when entry is omitted), arrives at the opposite border of the target area while preserving the orthogonal coordinate (x for north/south, y for east/west), clamped to target dimensions."),
        new("entry", new TextKind(), false, "Optional named entry point in the target area (alternative to preserve)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; crossing is allowed only while true."),
        new("blocked_text", new TextKind(), false, "Optional refusal narration shown when when is false."),
    ]);

    internal static readonly ObjectKind AreaExitsFieldKind = new(
    [
        new("north", AreaExitSideKind, false, "Sector crossed into when stepping past the north border (y < 0)."),
        new("east", AreaExitSideKind, false, "Sector crossed into when stepping past the east border (x >= width)."),
        new("south", AreaExitSideKind, false, "Sector crossed into when stepping past the south border (y >= height)."),
        new("west", AreaExitSideKind, false, "Sector crossed into when stepping past the west border (x < 0)."),
    ]);

    internal static readonly ObjectKind AreaSunFieldKind = new(
    [
        new("color", new TextKind(), false, "Sunlight color as #rgb or #rrggbb (defaults to #fff2dc); it warms toward the horizon."),
        new("intensity", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Sunlight strength at noon, evaluated live (>= 0; defaults to 2.2, the strength of the default key light it replaces)."),
        new("time", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "The hour of the day (0 to 24) evaluated live, for example \"(6 + campaign.steps / 4) % 24\": the sun rises in the east at 6, is highest at 12 and sets in the west at 18, and is off at night. Give time or direction."),
        new("direction", new ListKind(new NumberKind(), 3), false, "A fixed [x, y, z] direction the light travels (x east, y up, z south; for example [0.4, -1, 0.3]). Give time or direction."),
        new("shadows", new BooleanKind(), false, "If true, the sun casts shadows while the campaign's rendering asks for shadows."),
    ]);

    internal static readonly ObjectKind AreaCarriedLightFieldKind = new(
    [
        new("color", new TextKind(), false, "Light color as #rgb or #rrggbb (defaults to #ffcc8a)."),
        new("intensity", new NumberKind(), false, "Light strength (>= 0; defaults to 1.9)."),
        new("range", new NumberKind(), false, "Reach in cells (> 0; defaults to 7)."),
        new("decay", new NumberKind(), false, "Falloff with distance (>= 0; 0 is none, 2 is physical; defaults to 1.4)."),
        new("shadows", new BooleanKind(), false, "If true, the carried light casts shadows while the campaign's rendering asks for shadows."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Guard expression; the light is lit while true. Without it, the default rule for the party's torch applies."),
    ]);

    internal static readonly ObjectKind AreaLightingFieldKind = new(
    [
        new("ambient", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Ambient brightness expression evaluated live (0.0 pitch dark to 1.0 full bright; defaults to 1.0)."),
        new("tint", new ListKind(new ObjectKind(
        [
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; first matching entry provides the ambient tint color."),
            new("color", new TextKind(), true, "Ambient tint color as #rgb, #rrggbb or #rrggbbaa (for example \"#4466aa\" for moonlight or \"#ffaa55\" for dusk)."),
        ])), false, "Optional conditional ambient tint overrides (first matching entry wins)."),
        new("light_radius", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Optional base visibility/light radius in tiles (0 means full map visibility)."),
        new("torch_radius", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Optional visibility/light radius used instead of light_radius while any active party member has a \"light\"-tagged condition or equipped item."),
        new("los", new BooleanKind(), false, "If true, enables tile-based overhead line-of-sight visibility using tile blocks_sight flags and map walls."),
        new("sun", AreaSunFieldKind, false, "Optional sun (or moon): a directional light, placed by the hour of the day or by a fixed direction, that may cast shadows."),
        new("carried", AreaCarriedLightFieldKind, false, "Optional light the party carries at its eye (a torch or lantern): its color, strength, reach, falloff and shadows, and when it is lit. Without it the party carries a plain warm torch in first-person areas without open daylight, and in overhead areas while a member carries a light."),
        new("bounced", Domains.AreaBouncedLight.FieldKind, false, "Optional bounced light: what the area's lamps, sun, sky and glowing surfaces throw back from its walls and floors lights the rest of it. The scene's own fill then stands down to a plain, even one of ambient in its tint, so a low ambient lets the lamps do the work. For \"voxels\", \"edge_walls\" and place_mesh areas, and continuous ones with bounds. A light that moves is followed up to two seconds late: among bright lamps the party may do better without its plain torch (\"carried\": { \"when\": \"false\" })."),
        new("exposure", new NumberKind(), false, "What the picture's brightness is multiplied by (above 0; 1 leaves it as it is). Without it the picture follows the ambient: 0.14 + 0.86 x ambient."),
        new("tone_mapping", new EnumKind(["none", "neutral", "aces", "rolloff"]), false, "How light brighter than the screen can show is brought into it: \"none\" (the default) clips it to white, \"neutral\" compresses only the highlights and keeps colors true, \"aces\" adds film-like contrast and rolls highlights off to white, \"rolloff\" changes only what is near white and keeps its color. Choose it before tuning lights: the same ones read differently under each."),
    ]);


    internal static readonly ObjectKind TileOnStepFieldKind = new(
    [
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression checked before the step effect runs (for example \"campaign.var.transport == 'foot'\")."),
        new("text", new TextKind(), false, "Optional narration emitted when the step effect triggers."),
        new("event", new ReferenceKind("event"), false, "Event chain to run on entering this tile (alternative to operations)."),
        new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, ["damage", "heal", "kill", "revive", "set_attitude", "apply_condition", "remove_condition", "identify", "uncurse", "alter_stat", "alter_level", "advance_time", "journal_entry", "set_tile", "move_party", "teleport_party", "check", "if"])), false, "Inline non-combat operations run on affected party member(s) when entering this tile (alternative to event; damage and heal need an explicit track)."),
        new("member", new EnumKind(["party", "leader", "random"]), false, "Which active party member(s) receive inline operations: \"party\" (default), \"leader\" (first member), or \"random\" (one randomly chosen member)."),
        new("duration_days", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional campaign-day duration for any apply_condition operation in inline operations."),
        new("duration_steps", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional exploration-step duration for any apply_condition operation in inline operations."),
    ]);

    public static DefinitionType Tileset { get; } = new(
        "tileset",
        "A reusable 2D tile palette over a sheet asset: maps single-character glyphs to tile frames, deterministic variants, static or conditional passability, per-tile step effects, door flags, and declarative auto-tiling rules (4bit cardinal, wall_top 3/4 front/roof, or blob47 corner-aware Wang tiling).",
        [
            new("name", new TextKind(), true, "Display name."),
            new("sheet", new ReferenceKind("asset", "tileset"), true, "The sheet asset whose equal-sized frames hold the tile art (a tileset slot)."),
            new("tiles", new MapKind(new TextKind(), new ObjectKind(
            [
                new("name", new TextKind(), true, "Display name of this tile kind, for example \"Grass\", \"Cobble Road\" or \"Stone Wall\"."),
                Shared.Tags,
                new("tile", new IntegerKind(), false, "Single frame index in the sheet (0-based), or fallback frame when autotile/variants are omitted."),
                new("tile_when", new ListKind(new ObjectKind(
                [
                    new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), true, "Guard expression; first matching entry overrides this tile's rendered frame."),
                    new("tile", new IntegerKind(), true, "0-based frame index in the sheet used while when holds."),
                ])), false, "Optional conditional frame overrides evaluated dynamically (for example raised vs lowered drawbridges or lit vs unlit braziers)."),
                new("variants", new ListKind(new IntegerKind()), false, "Pool of frame indices chosen deterministically by cell coordinates (repeat indices to weight common variants)."),
                new("autotile", new ObjectKind(
                [
                    new("mode", new EnumKind(["4bit", "wall_top", "blob47"]), true, "Auto-tiling rule: \"4bit\" (16 cardinal N=1/E=2/S=4/W=8 bitmasks), \"wall_top\" (3/4 front face when south is open vs roof/top face when south connects), or \"blob47\" (47-tile corner-aware Wang blob)."),
                    new("base", new IntegerKind(), false, "Starting frame index for sequential layouts (base+0..15 for 4bit, base+0 front / base+1 top for wall_top, base+0..46 for blob47)."),
                    new("frames", new MapKind(new TextKind(), new IntegerKind()), false, "Explicit frame lookup overrides: \"0\"..\"15\" for 4bit, \"front\"/\"top\"/\"cap\" for wall_top, or 8-bit mask / canonical index \"0\"..\"46\" for blob47."),
                    new("connects_to", new ListKind(new TextKind()), false, "Additional single-character glyphs treated as matching neighbors (for example a bridge connecting to road, or a door connecting to wall)."),
                    new("out_of_bounds", new EnumKind(["same", "empty"]), false, "How map edges count for neighbor checks: \"same\" (the default, keeps border walls/water solid) or \"empty\" (paths end cleanly at borders)."),
                ]), false, "Declarative neighbor-aware auto-tiling rule."),
                new("passable", new BooleanKind(), false, "Whether the party or combatants may enter cells with this tile; defaults to true."),
                new("passable_when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional campaign/area expression evaluated dynamically during exploration movement (for example \"campaign.var.transport == 'ship'\"); overrides static passable in exploration while keeping static passable for tactical combat."),
                new("on_step", TileOnStepFieldKind, false, "Optional effect triggered after the party steps onto this tile: either an \"event\" reference or inline \"operations\" (such as swamp poison or lava damage)."),
                new("door", new BooleanKind(), false, "If true on a passable tile, transitions across it behave as doors in tile-first overhead areas."),
                new("cost", new IntegerKind(), false, "Movement cost to enter this tile in tactical combat (1 on normal ground, 2+ for rough terrain); defaults to 1."),
                new("blocks_sight", new BooleanKind(), false, "Whether this tile blocks line of sight in tactical combat (for example dense trees or building walls); defaults to false."),
                new("color", new TextKind(), false, "Optional #rgb or #rrggbb fallback swatch color for schematic views."),
            ])), true, "Tile definitions keyed by a single non-space character glyph."),
        ],
        """
        {
          "type": "tileset",
          "id": "village",
          "name": "Village Tiles",
          "sheet": "village-art:tiles",
          "tiles": {
            "g": { "name": "Grass", "variants": [0, 0, 1, 2], "color": "#457a3c" },
            "p": { "name": "Path", "autotile": { "mode": "4bit", "base": 16, "out_of_bounds": "empty" }, "color": "#b89b6a" },
            "w": { "name": "Wall", "passable": false, "autotile": { "mode": "wall_top", "base": 32 }, "color": "#6b665e" }
          }
        }
        """);

    internal static readonly ObjectKind WanderingEncounterEntryKind = new(
    [
        new("encounter", new ReferenceKind("encounter"), true, "The encounter that starts if this entry is picked."),
        new("weight", new IntegerKind(), false, "Relative weight (positive whole number, defaults to 1)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; entry is eligible only while true."),
    ]);

    internal static readonly IReadOnlyList<Field> WanderingPolicyFields =
    [
        new("chance", new NumberKind(), false, "Probability from 0 to 1 rolled on each check step (defaults to 0 when only zone overrides roll)."),
        new("every", new IntegerKind(), false, "Check only when elapsed steps is a multiple of this positive whole number (defaults to 1)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; wandering encounters roll only while true."),
        new("combat", new ReferenceKind("combat"), false, "Combat rules definition used for weighted encounters; defaults to the ruleset's sole combat definition."),
        new("scripted", new BooleanKind(), false, "When true, invokes the wandering.select_encounter hook on every matching check step without requiring a static chance roll or encounters list."),
        new("event", new ReferenceKind("event"), false, "Optional combat event to run instead of weighted encounters (for custom flee/win/lose chains)."),
        new("encounters", new ListKind(WanderingEncounterEntryKind), false, "Weighted encounter pool picked deterministically when a wandering check triggers."),
    ];

    private static readonly ObjectKind ContinuousFlightFieldKind = new(
    [
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Boolean guard allowing flight while true (for example \"campaign.var.fly_active\"). Omit to allow flight whenever not indoor."),
        new("speed", new NumberKind(), false, "Flight travel speed in world units per second (default 6.0)."),
        new("acceleration", new NumberKind(), false, "Flight acceleration in world units per second squared (default 24.0)."),
        new("drag", new NumberKind(), false, "Flight damping drag coefficient (default 8.0)."),
        new("ceiling", new NumberKind(), false, "Maximum Z height reachable while flying (default 16.0)."),
    ]);

    private static readonly ObjectKind ContinuousFallFieldKind = new(
    [
        new("safe_height", new NumberKind(), false, "Drop height in world units that lands safely without triggering the fall event (default 3.0)."),
        new("event", new ReferenceKind("event"), false, "Optional event run when landing from a fall greater than safe_height (skipped for leaps)."),
        new("height_var", new TextKind(), false, "Optional campaign variable ID updated with the landing fall height before running the fall event."),
    ]);

    private static readonly ObjectKind ContinuousSurfaceFieldKind = new(
    [
        new("id", new TextKind(), true, "Surface identifier (for example \"water\", \"lava\", \"mud\", \"road\")."),
        new("kind", new EnumKind(["ground", "fluid", "hazard", "slippery"]), false, "Broad surface classification: \"ground\" (default), \"fluid\", \"hazard\", or \"slippery\"."),
        new("when", EventTypes.Guard, false, "Optional guard expression; when present, this surface rule matches only while the guard holds."),
        new("passable_when", EventTypes.Guard, false, "Optional guard expression; when present and false (and not flying), grounded movement from a passable surface cannot enter this surface."),
        new("speed_scale", new NumberKind(), false, "Horizontal movement speed multiplier on this surface (default 1.0)."),
        new("speed_scale_when", new ListKind(new ObjectKind(
        [
            new("when", EventTypes.Guard, true, "Guard expression checked in order."),
            new("scale", new NumberKind(), true, "Horizontal movement speed multiplier when the guard holds (>= 0)."),
        ])), false, "Optional conditional speed_scale overrides evaluated in order; the first matching entry overrides speed_scale."),
        new("refusal", new TextKind(), false, "Optional message emitted when entry onto this surface is blocked by passable_when."),
        new("jump_scale", new NumberKind(), false, "Jump speed multiplier on this surface (default 1.0)."),
        new("on_enter", new ReferenceKind("event"), false, "Optional event run when stepping onto this surface from another surface."),
        new("on_stay", new ReferenceKind("event"), false, "Optional periodic event run every stay_interval_ms while standing on this surface."),
        new("stay_interval_ms", new IntegerKind(), false, "Interval in game milliseconds between on_stay ticks while standing on this surface (default 1000)."),
        new("min", new ListKind(new NumberKind(), 3), false, "Optional [x, y, z] lower corner of a world-space surface volume matching ground contact."),
        new("max", new ListKind(new NumberKind(), 3), false, "Optional [x, y, z] upper corner of a world-space surface volume matching ground contact."),
    ]);

    private static readonly ObjectKind ContinuousGeometryFieldKind = new(
    [
        new("floor_z", new NumberKind(), false, "Optional flat ground plane height Z spanning the area bounds (default 0.0 when omitted and no terrain/map floor exists)."),
        new("floor_surface", new TextKind(), false, "Optional surface ID assigned to the flat floor plane."),
        new("boxes", new ListKind(new ObjectKind(
        [
            new("min", new ListKind(new NumberKind(), 3), true, "[x, y, z] lower corner of the solid axis-aligned box."),
            new("max", new ListKind(new NumberKind(), 3), true, "[x, y, z] upper corner of the solid axis-aligned box."),
            new("surface", new TextKind(), false, "Optional surface ID for this solid box."),
            new("color", new TextKind(), false, "Optional hex color (#rrggbb) for the built-in continuous renderer."),
        ])), false, "Optional solid axis-aligned 3D boxes (walls, platforms, ledges, pillars) admitted into Engine collision."),
        new("ramps", new ListKind(new ObjectKind(
        [
            new("min", new ListKind(new NumberKind(), 3), true, "[x, y, z] lower corner of the sloped wedge ramp."),
            new("max", new ListKind(new NumberKind(), 3), true, "[x, y, z] upper corner of the sloped wedge ramp."),
            new("rise_toward", new EnumKind(["north", "east", "south", "west"]), true, "Direction in which the ramp rises from min.z to max.z."),
            new("surface", new TextKind(), false, "Optional surface ID for this ramp."),
            new("color", new TextKind(), false, "Optional hex color (#rrggbb) for the built-in continuous renderer."),
        ])), false, "Optional sloped 3D wedge ramps admitted into Engine collision."),
    ]);

    private static readonly ObjectKind ContinuousAreaFieldKind = new(
    [
        new("bounds", new ObjectKind(
        [
            new("min", new ListKind(new NumberKind(), 3), true, "[x, y, z] minimum corner of the continuous area."),
            new("max", new ListKind(new NumberKind(), 3), true, "[x, y, z] maximum corner of the continuous area."),
        ]), false, "World-space bounding box of this continuous area; defaults to the map/tilemap/terrain size or [0,0,-10]..[32,32,32]."),
        new("eye_height", new NumberKind(), false, "Camera height above feet in world units (default 1.5)."),
        new("body_radius", new NumberKind(), false, "Character collision capsule radius in world units (default 0.4)."),
        new("body_height", new NumberKind(), false, "Character collision capsule total height in world units (default 1.8)."),
        new("walk_speed", new NumberKind(), false, "Forward/back walk speed in world units per second (default 5.0)."),
        new("strafe_speed", new NumberKind(), false, "Strafe speed in world units per second (default 4.5)."),
        new("ground_acceleration", new NumberKind(), false, "Optional grounded horizontal acceleration in world units per second squared (omit for crisp FPS default proportional to walk_speed)."),
        new("ground_braking", new NumberKind(), false, "Optional grounded horizontal braking deceleration in world units per second squared when reversing or releasing movement keys (omit for crisp FPS default proportional to walk_speed)."),
        new("ground_friction", new NumberKind(), false, "Optional grounded horizontal friction coefficient (omit for crisp FPS default)."),
        new("turn_speed", new NumberKind(), false, "Yaw turn rate in degrees per second when holding turn_left/turn_right (default 120.0)."),
        new("pitch_speed", new NumberKind(), false, "Pitch look rate in degrees per second when holding look_up/look_down (default 90.0)."),
        new("pitch_min", new NumberKind(), false, "Minimum downward pitch angle in degrees (default -70.0)."),
        new("pitch_max", new NumberKind(), false, "Maximum upward pitch angle in degrees (default 70.0)."),
        new("max_slope", new NumberKind(), false, "Steepest walkable slope in degrees (default 45.0)."),
        new("step_height", new NumberKind(), false, "Maximum automatic step-up ledge height in world units (default 0.5)."),
        new("jump_speed", new NumberKind(), false, "Initial upward jump speed in world units per second (default 6.5)."),
        new("gravity", new NumberKind(), false, "Downward gravity acceleration in world units per second squared (default 18.0)."),
        new("air_control", new NumberKind(), false, "Airborne horizontal control factor 0..1 (default 0.35)."),
        new("indoor", new BooleanKind(), false, "If true, flight is disallowed inside this area even when flight.when holds."),
        new("flight", ContinuousFlightFieldKind, false, "Optional flight tuning and guard expression."),
        new("fall", ContinuousFallFieldKind, false, "Optional falling-height threshold, variable, and landing event hook."),
        new("surfaces", new ListKind(ContinuousSurfaceFieldKind), false, "Optional named surface rules (ground, fluid, hazard, slippery) with speed/jump multipliers and on_enter hooks."),
        new("geometry", ContinuousGeometryFieldKind, false, "Optional inline 3D collision & preview geometry (floor plane, solid boxes, sloped ramps)."),
        new("reticle", Domains.WorldInteractionDomain.ReticleFieldKind, false, "Optional 3D reticle targeting parameters (reach, cone_angle, elevation_tolerance, scan_radius)."),
        new("controls", new EnumKind(["standard", "fps"]), false, "Continuous input profile: \"standard\" (default: Q/E turn, PgUp/PgDn pitch) or \"fps\" (pointer-lock mouse-look, WASD move/strafe, Shift sprint, Space jump, E interact, Click/Ctrl primary fire, 1-9 hotbar, T pass-time, P superhot toggle)."),
        new("movement_mode", new EnumKind(["free", "step"]), false, "Optional continuous 3D movement style: \"free\" (smooth velocity, the default) or \"step\" (discrete glided strides and turn increments). Overrides campaign.camera.movement_mode."),
        new("step_stride", new NumberKind(), false, "Horizontal stride distance in world units for step-based movement (default 2.0)."),
        new("step_distance", new NumberKind(), false, "Horizontal post-collision travel distance in world units required to accrue one travel step for ElapsedSteps, periodic step_events, and wandering (default 1.0)."),
        new("step_mode", new EnumKind(["distance", "cell", "none"]), false, "How continuous travel accrues travel steps: \"distance\" (default, accumulates post-collision horizontal distance in increments of step_distance), \"cell\" (one step per crossed integer cell), or \"none\" (disable automatic travel step accounting)."),
        new("push_objects", new BooleanKind(), false, "Whether continuous player movement gently pushes loose .cubeobject bodies on contact (default true)."),
        new("turn_step_degrees", new NumberKind(), false, "Yaw turn increment in degrees for step-based movement (default 22.5)."),
        new("fov", new NumberKind(), false, "Optional vertical camera field of view in degrees (30 to 130; defaults to campaign.camera.fov, 90 in fps mode, or 70 otherwise)."),
        new("sprint_scale", new NumberKind(), false, "Horizontal movement speed multiplier when holding sprint (default 1.6)."),
        new("sprint_speed", new NumberKind(), false, "Optional explicit horizontal sprint speed in world units per second (overrides walk_speed * sprint_scale when > 0)."),
        new("primary_action", new TextKind(), false, "Optional fallback timed_action ID triggered by FPS primary fire (click/Ctrl) when no party-body timed_action matches the leader's currently equipped weapon's uses tag (or to disambiguate when multiple actions share that tag)."),
        new("hotbar_items", new ListKind(new TextKind()), false, "Optional ordered list of up to 9 item IDs/tags bound to FPS hotkeys 1-9 (`hotbar <n>`)."),
        new("hotbar_slots", new ListKind(new TextKind()), false, "Optional ordered list of up to 9 equipment slot IDs (e.g. `[\"main_gun\", \"sidearm\", \"melee\"]`) bound to FPS hotkeys 1-9 (`hotbar <n>`). Switching selects the active slot without unequipping items in other slots."),
        new("fps_viewmodel", new EnumKind(["sprite", "rigged_body", "headless_figure"]), false, "First-person weapon/body viewmodel mode: \"sprite\" (2D weapon sprite overlay, default) or \"rigged_body\" / \"headless_figure\" (renders the active pointman's headless 3D rigged_glb/parahuman rig + socket-mounted hand_r weapon GLB and suppresses the 2D sprite overlay)."),
        new("companions", Domains.Tactics.TacticsTypes.CompanionsFieldKind, false, "Optional party-member-backed 3D companion bodies configuration for this continuous area."),
    ]);

    internal static readonly ObjectKind AskTopicFieldKind = new(
    [
        new("keywords", new ListKind(new TextKind()), true, "Primary keyword (first) and optional aliases matched case-insensitively."),
        new("when", EventTypes.Guard, false, "Matched only while this holds."),
        new("requires", EventTypes.Guard, false, "Optional prerequisite guard (checked alongside when; may read speaker_attitude(), topic_asked(), speaker_faction(), etc.)."),
        new("once", new BooleanKind(), false, "If true, this topic entry can only be asked once per speaker (recorded in persistent speaker memory)."),
        new("attitude_delta", new IntegerKind(), false, "Optional integer adjustment applied to the current speaker's persisted attitude when this topic is asked."),
        new("text", new TextKind(), false, "Reply text; bracketed words or mentioned topic keywords automatically unlock as clickable topic chips."),
        new("unlocks", new ListKind(new TextKind()), false, "Optional explicit topic keywords unlocked into the party's known topics when this topic is asked."),
        new("next", new ReferenceKind("event"), false, "Optional event to run when this topic is asked."),
        new("exit", new BooleanKind(), false, "If true, leaves the conversation after running this topic instead of staying at the ask prompt."),
    ]);

    public static DefinitionType TopicTable { get; } = new(
        "topic-table",
        "A reusable keyword/topic dialogue registry shared across characters (referenced via ask.topic_tables or scene.ask.topic_tables), with per-topic requires, once, attitude_delta, and unlocks.",
        [
            new("name", new TextKind(), true, "Display name of this topic table."),
            new("topics", new ListKind(AskTopicFieldKind), true, "Reusable keyword topic entries."),
        ],
        """{ "type": "topic-table", "id": "umpani_lore", "name": "Umpani Topics", "topics": [{ "keywords": ["dark savant", "savant"], "requires": "speaker_attitude() >= 0", "once": true, "attitude_delta": 1, "text": "He seeks the [Astral Dominae].", "unlocks": ["astral dominae"] }] }""");

    public static DefinitionType Transport { get; } = new(
        "transport",
        "A mount or vehicle the party can board and dismount (for example a horse, ship, magic carpet, or balloon): supplies a movement speed in cells per step (and optional continuous_speed_scale for continuous 3D areas), terrain traversal policy (\"land\" or \"all\"), optional figure sprite override, indoor rule, and board/dismount hooks.",
        [
            new("name", new TextKind(), true, "Display name shown when boarding or dismounting (for example \"Horse\" or \"Magic Carpet\")."),
            new("sprite", new ReferenceKind("asset", "figure"), false, "Optional figure sheet drawn for the party token in overhead areas while aboard (area.party_sprites still takes precedence when matching)."),
            new("speed", new IntegerKind(), false, "Overhead exploration cells moved per step (whole number >= 1; defaults to 1, set 2 for a horse or carpet). Also used as the default speed multiplier in continuous 3D areas when continuous_speed_scale is omitted."),
            new("continuous_speed_scale", new NumberKind(), false, "Optional horizontal movement speed multiplier in continuous 3D areas (> 0; defaults to speed when omitted)."),
            new("terrain", new EnumKind(["land", "all"]), false, "Overhead terrain passability policy: \"land\" (default, follows normal tilemap passability) or \"all\" (flies/travels over water, mountains and impassable tiles while staying inside area bounds; tactical combat still uses static passability)."),
            new("allow_indoor", new BooleanKind(), false, "Whether this transport may be boarded inside areas marked indoor: true (defaults to false)."),
            new("on_board", new ReferenceKind("event"), false, "Optional event run immediately after boarding succeeds."),
            new("on_dismount", new ReferenceKind("event"), false, "Optional event run immediately after dismounting succeeds."),
        ],
        """
        {
          "type": "transport",
          "id": "horse",
          "name": "Horse",
          "sprite": "my-art:horse_rider",
          "speed": 2,
          "terrain": "land",
          "allow_indoor": false
        }
        """);

    public static DefinitionType Area { get; } = new(
        "area",
        "A map: either a first-person edge-wall grid (\"map\") or an Ultima-style 2D overhead tilemap (\"view\": \"overhead\" with \"tilemap\", and optional \"map\"), plus cell features, optional step wandering policy and named entry points.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("view", new EnumKind(["first_person", "overhead", "isometric"]), false, "How this area is explored: \"first_person\" (3D first-person dungeon or outdoor view, the default), \"overhead\" (2D top-down 72-degree tilemap view with cardinal movement), or \"isometric\" (orthographic 2:1 dimetric axonometric camera at yaw 45 deg / pitch 30 deg, independent of world renderer; customize via \"camera\")."),
            new("camera", Domains.WorldCameraConfig.FieldKind, false, "Optional world-renderer-agnostic camera settings (preset: isometric/dimetric/true_isometric/overhead/first_person, projection, yaw, pitch, ortho_size, zoom, distance, clamp_bounds, input_mapping, target). Overrides campaign.camera (`tales schema camera`)."),
            new("indoor", new BooleanKind(), false, "If true, this area is indoors: outdoor-only party transports (allow_indoor: false) cannot be boarded here."),
            new("renderer", new TextKind(), false, "The area renderer kind that draws it (`tales schema renderers`): \"edge_walls\" (from its map), \"tilemap\" (from its tilemap), \"voxels\" (from its map and its \"voxels\" block), \"terrain\" (its \"terrain\" block, optionally composed with \"place_mesh\"), \"mesh_kit\" (from its \"mesh_kit\" modular .glb kit), \"place_mesh\" (multi-part 3D place meshes with doors, switches, lights, and triggers), \"continuous\" (inline continuous geometry) or a kind a native domain registers. Omit it to draw a tilemap area as a tilemap and any other from its map."),
            new("generate", new ObjectKind(
            [
                new("generator", new ReferenceKind("generator"), true, "The generator (`tales schema generator`) that makes this area's map or tilemap, cells and entries."),
                new("seed", new IntegerKind(), true, "The seed, 0 or more; the same seed always makes the same area."),
                new("instance", new TextKind(), false, "The instance key (default \"main\"): lowercase letters, digits and underscores."),
                new("params", new MapKind(new TextKind(), new NumberKind()), false, "Values for the generator's params, such as { \"depth\": 2 }."),
            ]), false, "Make this area with a generator while the module loads, in place of map or tilemap. The area's own fields are written over what the generator makes: entries by name, cells by position, other fields whole. `tales module inspect` shows the result."),
            new("map", new ListKind(new TextKind()), false, "The edge-wall grid as " + Campaigns.AreaMap.FormatDescription + " Optional when tilemap, continuous, place_mesh, or generate is provided."),
            new("continuous", ContinuousAreaFieldKind, false, "Optional continuous 3D spatial world settings (Engine ISpatialService collision, free-look yaw/pitch camera, held movement, slopes, gravity, falling, surfaces, and flight)."),
            new("place_mesh", Domains.PlaceMeshDomain.AreaPlaceMeshFieldKind, false, "Optional multi-part 3D place mesh (static/door/switch geometry, repeat UVs, alpha cutout/emissive materials, placed objects over terrain heightfields, stationary lights, and 3D trigger volumes)."),
            new("sectors", new TextKind(), false, "Optional module-relative spatial streaming manifest path (for example \"sectors/manifest.json\") for ring-based streaming of place meshes, cell prefabs, and proximity-pooled actor figures."),
            new("interactables", Domains.WorldInteractionDomain.AreaInteractablesFieldKind, false, "Optional 3D world-space interactables (fixtures, surfaces, 3D doors, locked/trapped containers, perception-gated secrets, and world characters) targeted by the 3D reticle."),
            new("automap", Domains.AutomapDomain.AreaAutomapFieldKind, false, "Optional continuous/3D automap raster grid, landmarks, sight radius, and live detection rules."),
            new("wrap", new BooleanKind(), false, "If true, stepping across a passable outer border edge wraps toroidally to the opposite edge of the map."),
            new("exits", AreaExitsFieldKind, false, "Optional seamless border exits (north/east/south/west) for multi-sector worlds, preserving the orthogonal coordinate across borders."),
            new("parent", new ObjectKind(
            [
                new("area", new ReferenceKind("area"), true, "Parent/overworld area reached when escaping or exiting this dungeon/interior."),
                new("entry", new TextKind(), true, "Named entry point in the parent area."),
            ]), false, "Optional parent area link used by teleport_party with destination: \"parent\" (for example dungeon X-it / Escape spells)."),
            new("level_up", new ObjectKind(
            [
                new("area", new ReferenceKind("area"), true, "Area one level above this dungeon level."),
                new("entry", new TextKind(), true, "Named entry point in the upper area."),
            ]), false, "Optional upward vertical dungeon link used by teleport_party with destination: \"up\" (for example Y-up / Ascend spells)."),
            new("level_down", new ObjectKind(
            [
                new("area", new ReferenceKind("area"), true, "Area one level below this dungeon level."),
                new("entry", new TextKind(), true, "Named entry point in the lower area."),
            ]), false, "Optional downward vertical dungeon link used by teleport_party with destination: \"down\" (for example Z-down / Descend spells)."),
            new("tilemap", TilemapFieldKind, false, "Multi-layer 2D auto-tiled tilemap. Required when map is omitted; also renders the ground plane (and extruded blocks_sight boundaries) in first_person outdoor sectors."),
            new("roofs", AreaRoofsFieldKind, false, "Optional per-building overhead roof footprints cut away while the party stands inside them (visual-only; pairs with tilemap.roof_layer, place_mesh cutaways, and cube_objects cutaways without affecting passability or witness/LOS)."),
            new("cube_objects", Domains.CubeObjectStructures.AreaFieldKind, false, "Optional static or cutaway .cubeobject buildings and multi-part/multi-tile structures composable over terrain heightfields, place_mesh, continuous, or tilemap areas — supporting area.roofs[] cutaway bindings, terrain height anchoring with automatic foundation skirts, sector streaming, and exact voxel-accurate walk/wall collision."),
            new("terrain", AreaTerrainFieldKind, false, "With \"renderer\": \"terrain\": the heightfield ground under the area's map, its grounds and its vegetation (see `tales schema renderers`), in metres."),
            new("voxels", AreaVoxelsFieldKind, false, "With \"renderer\": \"voxels\": how the area is built from voxels over its map (see `tales schema renderers`), with heights in voxels and sizes in metres."),
            new(Domains.Flows.FlowsDomain.FieldName, Domains.Flows.FlowsDomain.AreaFieldKind, false, "With \"renderer\": \"voxels\": smoke, heat and water that run through the area's rooms, doors and shot holes, where they come from, and what they do to sight and walking. A world unit counts as a metre."),
            new("mesh_kit", Domains.MeshKitDomain.AreaMeshKitFieldKind, false, "With \"renderer\": \"mesh_kit\": modular .glb kit assembly over the area's map and/or 2D auto-tiled layers, combined into one material-grouped area mesh (see `tales schema mesh_kit`)."),
            new("sky", AreaSkyFieldKind, false, "Optional open sky and horizon backdrop for first_person outdoor sectors (omits the closed dungeon ceiling and supports conditional day/dusk/night sky colors)."),
            new("lighting", AreaLightingFieldKind, false, "Optional dynamic ambient lighting, conditional tint, torch/light radius, and overhead line-of-sight visibility settings."),
            new("atmosphere", AreaAtmosphereFieldKind, false, "Optional environmental FX atmosphere for this area: distance fog, bloom budget, wind, weather precipitation (rain/snow/dust/spores), and looping ambient fx definitions."),
            new("fog_of_war", new EnumKind(["explored", "none"]), false, "Map/minimap Fog of War mode: \"explored\" (the default — tracks unseen, explored, and currently visible cells) or \"none\" (always reveal the full map). Overrides campaign.fog_of_war."),
            new("sight_radius", new IntegerKind(), false, "Optional positive sight radius in tiles (>= 1) for map Fog of War when lighting does not supply an active light_radius/torch_radius (defaults to campaign.sight_radius, else 5 in first_person or 6 in overhead)."),
            RustyTales.Core.Domains.Tactics.TacticsTypes.CellSlots("area"),
            new("clock", AreaClockFieldKind, false, "Optional clock mode for this area (\"turn\", \"real_time\" or \"stepped\"; overrides campaign.clock's mode). The step size is the campaign's."),
            new("turn_mode", new EnumKind(["steps", "per_action"]), false, "Optional exploration turn cadence for this area (\"steps\", the default where actors step on movement, or \"per_action\" where every successful world-mutating action or `pass` advances actors once; overrides campaign.turn_mode)."),
            new("board", new ObjectKind(
            [
                new("objects_block", new BooleanKind(), false, "If true, map objects (static and spawned) default to blocking party and actor movement unless their own blocking is false (default false)."),
                new("carry_across_areas", new BooleanKind(), false, "Whether party-attached board objects travel with the party across area exits and doors (default true)."),
                new("click_mode", new EnumKind(["auto", "step_or_inspect", "inspect", "select", "none"]), false, "How non-debug left-clicks on an overhead/isometric board behave: \"auto\" / \"step_or_inspect\" (default: fires board.cell_clicked hook if registered, else inspects a clicked occupant/actor, else steps to an orthogonally adjacent passable cell, else selects the cell silently), \"inspect\" (inspect clicked occupant/actor or select cell without stepping), \"select\" (silently update world_camera.selected_cell), or \"none\" (ignore viewport clicks)."),
            ]), false, "Optional grid-board occupancy and click policy for puzzle and Sokoban-style exploration areas."),
            new("rooms", new ListKind(new ObjectKind(
            [
                new("x", new IntegerKind(), true, "Leftmost cell X of the room rectangle (inclusive of its west perimeter wall)."),
                new("y", new IntegerKind(), true, "Topmost cell Y of the room rectangle (inclusive of its north perimeter wall)."),
                new("width", new IntegerKind(), true, "Room width in cells (inclusive of perimeter walls)."),
                new("height", new IntegerKind(), true, "Room height in cells (inclusive of perimeter walls)."),
            ])), false, "Optional wall-inclusive room rectangles used by camera.follow: \"room\" to snap fixed overhead framing per room across doorways (emitted automatically by the room_grid generator step)."),
            new("party_sprites", PartySpritesFieldKind, false, "Optional conditional figure sheet overrides for the party token in overhead areas (checked before campaign.party_sprites; first matching entry wins)."),
            new("wall_set", new ReferenceKind("asset", "wall_set"), false, "The image the first-person view draws the area with (a wall_set slot: wall and door regions)."),
            new("wall_style", new EnumKind(["slab", "sprite_quads"]), false, "Optional edge-wall geometry style for first-person map areas: \"slab\" (default thickened walls with corner posts) or \"sprite_quads\" (thin zero-thickness double-sided cell-edge quads omitting slab sides and corner posts, ideal for alpha-clipped forest/tree walls). Overrides wall_set.wall_style."),
            new("view_2d", new ObjectKind(
            [
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; when false, disables the 2D view provider and restores normal 3D area rendering."),
                new("sheet", new ReferenceKind("asset", "picture"), false, "Optional shared sprite sheet asset (media: \"sheet\" with frame_size) indexed by per-cell \"frames\" or \"fallback_frame\"."),
                new("fallback", new ReferenceKind("asset", "picture"), false, "Optional fallback 2D picture/sheet/vignette shown for any (cell, facing) without an explicit entry; omit to fall back to normal 3D rendering."),
                new("fallback_frame", new IntegerKind(), false, "Optional 0-based frame index into \"sheet\" used when a (cell, facing) has no explicit entry."),
                new("cells", new ListKind(new ObjectKind(
                [
                    new("at", new ListKind(new IntegerKind(), 2), true, "[x, y] cell coordinates."),
                    new("sheet", new ReferenceKind("asset", "picture"), false, "Optional cell-specific sheet asset overriding view_2d.sheet for this cell's \"frames\"."),
                    new("views", new ObjectKind(
                    [
                        new("north", new ReferenceKind("asset", "picture"), false, "2D picture, animated sheet, or vignette shown when facing north."),
                        new("east", new ReferenceKind("asset", "picture"), false, "2D picture, animated sheet, or vignette shown when facing east."),
                        new("south", new ReferenceKind("asset", "picture"), false, "2D picture, animated sheet, or vignette shown when facing south."),
                        new("west", new ReferenceKind("asset", "picture"), false, "2D picture, animated sheet, or vignette shown when facing west."),
                    ]), false, "Per-facing 2D picture/sheet assets for this cell (north, east, south, west)."),
                    new("frames", new ObjectKind(
                    [
                        new("north", new IntegerKind(), false, "0-based frame index in \"sheet\" when facing north."),
                        new("east", new IntegerKind(), false, "0-based frame index in \"sheet\" when facing east."),
                        new("south", new IntegerKind(), false, "0-based frame index in \"sheet\" when facing south."),
                        new("west", new IntegerKind(), false, "0-based frame index in \"sheet\" when facing west."),
                    ]), false, "Per-facing 0-based frame indices into \"sheet\" for this cell (north, east, south, west)."),
                ])), false, "Per-cell, per-facing 2D view entries."),
            ]), false, "Optional first-person 2D view provider: renders a 2D picture, animated sheet, or sheet frame selected by party (x, y, facing) in the main view while the edge-wall map continues driving movement, collision, exits, events, automap, LOS, combat, and saves. Event pictures override it; exiting the area or clearing/disabling \"when\" restores normal 3D rendering."),
            new("wandering", new ObjectKind(
            [
                .. WanderingPolicyFields,
                new("zones", new MapKind(new TextKind(), new ObjectKind(WanderingPolicyFields)), false, "Optional per-zone overrides (for example higher rates or separate encounter pools inside \"lair\" or \"room\" zones)."),
            ]), false, "Step-based wandering encounter policy checked after movement when no cell event interrupted."),
            new("step_events", StepEventsFieldKind, false, "Optional periodic exploration step events (for example area-specific upkeep, torch countdowns, or hazards) run every N steps while in this area."),
            new("triggers", AreaTriggersFieldKind, false, "Optional puzzle-room floor triggers (pressure plates, weighted plates, keyhole sockets, switches) that open doors/secret walls, set variables, or run events."),
            new("objects", AreaObjectsFieldKind, false, "Optional interactive adventure objects at map cells, driven by declarative verb-noun rules (`look at <obj>`, `climb <obj>`, `throw <item> at <obj>`, `use <item> on <obj>`, `give <item> to <obj>`, `cast <spell> at <obj>`). Only characters have schedules; objects appear and disappear with `when` or move through events, so write a vehicle that keeps a schedule as one of the area's characters."),
            new("floor_items", AreaFloorItemsFieldKind, false, "Optional initial item stacks resting on dungeon floor cells (can be picked up, dropped, or thrown onto weighted pressure plates)."),
            new("cells", new ListKind(new ObjectKind(
            [
                new("at", new ListKind(new IntegerKind(), 2), true, "[x, y] of the cell; x west to east and y north to south, from 0."),
                new("zone", new TextKind(), false, "A zone tag for the cell."),
                new("owner", new TextKind(), false, "Optional owner of this cell/property: \"party\", \"none\", \"character:<id>\", or \"faction:<id>\"."),
                new("darkness", new BooleanKind(), false, "If true, this cell is pitch dark: distant walls, props and automap are obscured unless any party member has a condition or equipped item tagged \"light\"."),
                new("antimagic", new BooleanKind(), false, "If true, entering this cell dispels step-timed and \"magic\"-tagged conditions and blocks spellcasting while here."),
                new("spinner", new BooleanKind(), false, "If true, entering this cell silently randomizes the party's facing."),
                new("pit", CellPitFieldKind, false, "Optional vertical pit/chute that drops the party (and thrown items) to another level or cell with optional fall damage while active."),
                new("backdrop", new ReferenceKind("asset", "picture"), false, "The picture shown over the view in the cell (a picture slot)."),
                new("prop", new ObjectKind(
                [
                    new("sprite", new ReferenceKind("asset", "figure"), true, "The sheet standing in the cell (a figure slot): a chest, a pillar, bones, a guard."),
                    new("animation", new TextKind(), false, "Optional named sheet animation clip to play on this prop (defaults to \"idle\", else the sheet's first animation, else static frame 0)."),
                    new("loop", new BooleanKind(), false, "Optional loop override for this prop's animation (true to loop, false for one-shot; defaults to the clip's own \"loop\")."),
                    new("facing", new EnumKind(Campaigns.Facings.Names), false, "The side a figure that turns (a model, a directional_stills sheet) faces. Defaults to south."),
                    new("hidden", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false,
                        "While this is true the prop isn't there, for example \"campaign.var.chest_opened\" or \"area.var.chest_opened\"; it may read campaign.var, area.var, campaign.steps or campaign.days."),
                    new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false,
                        "Show the prop only while this holds, for example \"floor(campaign.steps / 16) % 8 == 3\"; may read campaign.var, area.var, campaign.steps, campaign.days or carried(...). Combined with hidden when both are present."),
                    new("fx", new ReferenceKind("fx"), false, "Optional looping fx definition attached to this prop (active only while the prop is visible)."),
                    new("sound", PropSoundFieldKind, false, "Optional looping spatial 3D audio emitter attached to this prop (active only while the prop is visible)."),
                ]), false, "Something standing in the middle of the cell in the first-person or overhead view. It doesn't block movement."),
                new("prefab", CellPrefabFieldKind, false, "Optional reusable stateful world prop prefab placed in this cell (sprite/mesh, multi-state guards, attached FX, dynamic light, spatial audio, and optional interaction)."),
                new("fx", CellFxFieldKind, false, "Optional environmental fx placements anchored in this cell (torches, braziers, mist, portals, decals, dynamic lights)."),
                new("sounds", CellSoundsFieldKind, false, "Optional looping spatial 3D audio emitters anchored in this cell (crackling fire, fountain, humming portal)."),
                new("event", new ReferenceKind("event"), false, "The event that runs when the party enters the cell (or interacts with it when interact is true)."),
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Run the cell's event only while this holds, for example \"floor(campaign.steps / 16) % 8 == 3\" or \"carried(item.tag.rune) > 0\"; checked before once-only marks the cell fired."),
                new("passable_when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional per-cell boolean expression overriding the tilemap glyph's static passable (and tile-level passable_when) at this cell, for example \"campaign.var.door_40_96\"; lets multiple doors share one tileset glyph with independent open/closed state."),
                new("one_way", new EnumKind(["north", "east", "south", "west"]), false, "Optional one-way travel direction through this tilemap cell (for example \"east\" allows west→cell→east movement and facing-cell interaction from the west, while blocking the reverse direction, matching explicit map Edge.OneWay* semantics)."),
                new("passable_from", new ListKind(new EnumKind(["north", "east", "south", "west"])), false, "Optional list of sides from which this tilemap cell may be entered (for example [\"west\"] allows entering from the west moving east and blocks entering from other sides). Cannot be combined with one_way on the same cell."),
                new("facing", new EnumKind(["north", "east", "south", "west"]), false, "Run the event only when the party faces this way."),
                new("interact", new BooleanKind(), false, "If true, the cell's event runs on explicit interaction (`read`, `press`, `pull`, `examine`, `interact`, or `search`) instead of automatically on stepping onto the cell."),
                new("label", new TextKind(), false, "Optional short player-facing action label shown in `look` and the Context panel when interact is true (for example \"Read Sign\" or \"Drink from Well\")."),
                new("once", new BooleanKind(), false, "If true, the event runs only the first time."),
            ])), false, "Cells with features."),
            new(Modules.AreaCharacters.FieldName, new ListKind(new JsonObjectKind()), false, "The people and creatures who live here, each written as a character definition without its type (see `tales schema character`): { \"id\": \"smith\", \"name\": \"Hild\", \"position\": { \"at\": [4, 2] }, \"behavior\": { \"movement\": \"wander\" }, \"services\": { \"talk\": \"smith_talk\" } }. The area is filled in, and each has the ID <area>.<id>, by which others extend, patch or refer to it. An entry can extend a character, so several people can share one."),
            new("search", new ReferenceKind("check"), false, "The ruleset check used by the search command to discover secret doors around the party; when omitted, a check named search is used if the ruleset provides one."),
            new("doors", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), true, "Door name used by open events and commands."),
                new("at", new ListKind(new IntegerKind(), 2), true, "[x, y] of the cell whose side is the door."),
                new("facing", new EnumKind(["north", "east", "south", "west"]), true, "The cell side containing the door."),
                new("locked", new BooleanKind(), false, "Whether the door starts locked; true is the default when this field is omitted."),
                new("blasts", new BooleanKind(), false, "Whether a charge blows it open though it is locked, in an area with flows.blasts. Defaults to false; one that is not locked always breaks."),
                new("open_when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional live boolean expression (for example \"has_group('crystal', 3)\"): while true this door is open and passable; while false it closes and blocks passage."),
                new("key", new ReferenceKind("item"), false, "An item that opens the door without being consumed."),
                new("pick", new ReferenceKind("check"), false, "A check any party member may succeed at to pick the lock."),
                new("force", new ReferenceKind("check"), false, "A check any party member may succeed at to force the door."),
                new("event", new ReferenceKind("event"), false, "An event chain that may unlock the door; an open event names this door."),
                new("opening_hours", Domains.ClockDomain.OpeningHoursFieldKind, false, "Optional calendar schedule gating this door or residence."),
                new("owner", new TextKind(), false, "Optional owner of this door: \"party\", \"none\", \"character:<id>\", or \"faction:<id>\"."),
                new("trap", new ObjectKind(
                [
                    new("damage", new TextKind(), false, "Damage expression rolled when the trap springs (default \"1d6\")."),
                    new("track", new ReferenceKind("track"), false, "Optional track lowered by trap damage."),
                    new("text", new TextKind(), false, "Optional narration when the trap springs."),
                    new("disarm_dc", new IntegerKind(), false, "Optional disarm difficulty hint."),
                ]), false, "Optional initial trap armed on this door."),
                new("surface", new TextKind(), false, "With renderer \"voxels\": optional surface name in voxels.surfaces rendered on this door leaf instead of voxels.doors (for example keycard-coded, exit, or secret doors)."),
                new("jamb_surface", new TextKind(), false, "With renderer \"voxels\": optional surface name in voxels.surfaces rendered on this doorway's arch lintel and flanking jamb posts so special/locked doorways telegraph down a corridor."),
            ])), false, "Locked door declarations. Each one names a DD map edge and at least one key, pick, force or event mechanism when locked."),
            new("lights", new ListKind(Domains.PlaceMeshDomain.LightFieldKind), false, "Optional stationary lights in this area, point lights and spots (supported in voxel, classic, mesh_kit, continuous, and place_mesh areas, with optional steady/flicker/pulse/strobe animation and runtime TS set_light control)."),
            new("edges", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), true, "Unique edge ID within this area, referenced by set_walls and area.edge.<id> / area.edge_open.<id> expressions."),
                new("at", new ListKind(new IntegerKind(), 2), true, "[x, y] of the cell whose side is named."),
                new("facing", new EnumKind(["north", "east", "south", "west"]), true, "The cell side being named."),
            ])), false, "Named map edges in this area (for example retractable walls, portcullises, or rubble barriers rewritten by set_walls and queried via area.edge.<id> / area.edge_open.<id>)."),
            new("entries", new MapKind(new TextKind(), new ObjectKind(
            [
                new("at", new ListKind(new IntegerKind(), 2), true, "[x, y] of the cell."),
                new("facing", new EnumKind(["north", "east", "south", "west"]), true, "Which way the party faces on arrival."),
                new("pos", new ListKind(new NumberKind(), 3), false, "Optional exact continuous 3D arrival point [x, y, z] (overrides at when standing in a continuous area)."),
                new("yaw", new NumberKind(), false, "Optional continuous arrival heading in degrees clockwise from north (overrides facing in continuous areas)."),
                new("pitch", new NumberKind(), false, "Optional continuous arrival look pitch in degrees (positive looking up; default 0)."),
            ])), true, "Named places the party can arrive at (by starting or by teleport); arriving doesn't run the cell's event."),
        ],
        """
        {
          "type": "area",
          "id": "hall",
          "name": "Hall",
          "map": [
            "+--+--+",
            "|     |",
            "+  +DD+",
            "|  |  |",
            "+--+--+"
          ],
          "doors": [ { "id": "gate", "at": [1, 0], "facing": "south", "key": "classic:key" } ],
          "cells": [ { "at": [1, 1], "event": "gate", "once": true } ],
          "lighting": {
            "ambient": "0.4",
            "bounced": { "spacing": 0.5, "bounces": 3 },
            "exposure": 1.6,
            "tone_mapping": "aces",
            "carried": { "color": "#ffc68a", "range": 5, "decay": 1.6 }
          },
          "lights": [
            { "id": "lamp", "pos": [0.5, 0.5, 0.9], "color": "#ffebcf", "intensity": 8, "range": 5, "kind": "spot", "angle": 150, "softness": 0.8, "shadows": true }
          ],
          "entries": { "start": { "at": [0, 0], "facing": "east" } }
        }
        """);

    internal static readonly ObjectKind CampaignRenderingFieldKind = new(
    [
        new("shadows", new BooleanKind(), false, "If true, lights that ask for shadows (a sun, a carried light, an area's lamp or an FX light with \"shadows\") cast them; a campaign without it pays nothing for shadows."),
        new("shadow_budget", new IntegerKind(), false, "Most shadow layers drawn at once (>= 0; 0 for no limit; a spot takes 1, a sun 4, a point light 6)."),
        new("steady_sun_shadows", new BooleanKind(), false, "If true, a sun's shadows hold still on the world while the camera turns and moves, instead of being fitted anew to each view (defaults to false)."),
        new("gpu_culling", new BooleanKind(), false, "If true, the graphics card finds out which parts are in view, and the processor needn't list them anew whenever the camera moves: worth trying for areas of thousands of parts, such as halls of small voxels, though it helps some machines and not others (defaults to false)."),
        new("ambient_occlusion", new EnumKind(["off", "screen_space"]), false, "Ambient occlusion darkening creases and corners (defaults to off)."),
        new("ambient_occlusion_strength", new NumberKind(), false, "How dark ambient occlusion makes a crease (>= 0; defaults to 1)."),
        new("ambient_occlusion_radius", new NumberKind(), false, "How far ambient occlusion looks for what closes a crease in, in world units, a cell being 1 wide (> 0; defaults to 0.75)."),
        new("antialiasing", new EnumKind(["off", "msaa", "temporal"]), false, "How edges are smoothed: \"msaa\" (the default) smooths the edges of shapes, \"temporal\" gathers fine detail and glints over several frames too, \"off\" leaves them jagged."),
        new("cursor", new EnumKind(["unlocked", "confined"]), false, "The mouse cursor while playing: \"unlocked\" (the default) moves freely in and out of the window; \"confined\" keeps it inside the game window."),
    ]);

    public static DefinitionType Campaign { get; } = new(
        "campaign",
        "Where a campaign starts and who may play it. A campaign module has exactly one.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("start", new ObjectKind(
            [
                new("area", new ReferenceKind("area"), true, "The starting area."),
                new("entry", new TextKind(), true, "The entry point there."),
            ]), true, "Where the party begins."),
            new("party", new ObjectKind(
            [
                new("min", new IntegerKind(), false, "Fewest characters allowed in the active party (default 0; 0 for party-free campaigns or campaigns that assemble a party in play)."),
                new("max", new IntegerKind(), true, "Most characters (0 for party-free campaigns)."),
                new("fallen", new EnumKind([Domains.PartyFields.Carried, Domains.PartyFields.Left]), false, "What happens to its dead: \"carried\" (the default) keeps them in the party, unable to act; \"left\" takes them out of it, lying where they died with their belongings, while anyone else in it still stands."),
            ]), false, "Optional party size (0 <= min <= max; min defaults to 0). Omit (or set max: 0) for a party-free campaign."),
            new("player", new ReferenceKind("character"), false, "The one character the player plays, instead of a party: they carry their own pack, and nobody can join them. Goes without party, starting_party, starting_roster and wipe."),
            new("inventory", new ObjectKind(
            [
                new("shared", new BooleanKind(), false, "If true (the default), the party carries one pack between them; if false, each character carries their own, and what the party finds or buys goes to the first member with room."),
                new("spaces", new IntegerKind(), false, $"Grid spaces in a pack, a whole number of rows; without it, {PackRules.DefaultSpaces}. Equipping, unequipping, buying and moving refuse when the pack they fill has no free space; items an event gives are never lost, they fill new spaces past the last."),
                new("columns", new IntegerKind(), false, $"Spaces in a grid row; without it, {PackRules.DefaultColumns}. spaces must be a multiple of it (unless fill_panel is true)."),
                new("fill_panel", new BooleanKind(), false, "If true, the inventory pack grid expands its columns to fill the available pack pane width cleanly (default false)."),
                new("show_coords", new BooleanKind(), false, "Whether to draw A1/B1 cell coordinate labels on pack grid cells (default true)."),
                new("max_weight", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional carry weight capacity expression (per member when shared is false, or total party pack capacity when shared is true; self is the carrying character). Picking up or moving items into a pack refuses when total weight would exceed this limit."),
            ]), false, "How the party carries what it isn't wearing: one shared pack or one each, how many grid spaces a pack has, optional multi-slot grid sizing, coordinate visibility, and carry weight capacity."),
            new("intro", new ReferenceKind("event"), false, "An event that runs before the first command."),
            new("skin", new ReferenceKind("skin"), false, "How the Game's panels look while this campaign plays, unless the player picks another skin."),
            new("party_sprites", PartySpritesFieldKind, false, "Optional conditional figure sheet overrides for the party token in overhead areas (for example a ship, horse or balloon while a transport variable is set; first matching entry wins)."),
            new("step_events", StepEventsFieldKind, false, "Optional periodic exploration step events (for example food upkeep or torch countdowns) run every N steps across the campaign."),
            new("hud", HudFieldKind, false, "Optional declarative HUD readouts evaluated live against campaign/area variables (for example wind, moons, torches, or quest counters) and projected into the UI."),
            new("actions", ActionsFieldKind, false, "Optional declarative exploration actions invoked via `act <id>` or `<id>` (and rendered as UI buttons) whenever their guard holds, running an authored event or scene."),
            new("codex", CodexFieldKind, false, "Optional declarative Codex / Quest Journal entries (with optional `done` and `steps` objective tracking) surfaced whenever their guard holds, inspectable via `journal`, `codex [category]`, and the Game's Codex/Journal drawer."),
            new("starting_party", new ListKind(new ReferenceKind("character")), false, "Pre-authored characters who start the campaign as the party. Omit for campaigns that start empty or assemble a party in play."),
            new("hotbar_slots", new IntegerKind(), false, $"Optional initial hotbar slot count (1..{Domains.HotbarState.MaxSlot}; defaults to {Domains.HotbarState.DefaultSlotCount}). Can be expanded at runtime via the hotbar_capacity script op."),
            new("starting_hotbar", new ListKind(new ObjectKind(
            [
                new("slot", new IntegerKind(), true, "1-based hotbar slot (1..12)."),
                new("kind", new EnumKind(["item", "spell", "action", "command"]), true, "Binding kind: item, spell, action, or command."),
                new("id", new TextKind(), true, "Item ID, spell ID, timed_action ID, or command line."),
                new("member", new IntegerKind(), false, "Optional 1-based party member index (defaults to 1; ignored when shared is true)."),
                new("shared", new BooleanKind(), false, "If true, binds the shared party hotbar slot."),
                new("label", new TextKind(), false, "Optional short slot label."),
            ])), false, "Optional initial persistent hotbar bindings seeded when a new campaign starts (`HotbarDomain`)."),
            new("spellbook", new ObjectKind(
            [
                new("quick_spell", new ObjectKind(
                [
                    new("assign_command", new TextKind(), false, "Optional custom command template dispatched alongside `quickspell set <member> <spell>` (supports {member}, {spell}, {spell_id} placeholders)."),
                    new("clear_command", new TextKind(), false, "Optional custom command template dispatched alongside `quickspell clear <member>` (supports {member})."),
                    new("cast_command", new TextKind(), false, "Optional custom command template dispatched by `quickspell cast <member>` instead of `cast <member> <spell>` (supports {member}, {spell}, {spell_id}, {target})."),
                ]), false, "Optional command hooks synchronizing native per-member Quick Spells with a ruleset's custom quick-spell script commands."),
            ]), false, "Optional Spellbook drawer configuration, including quick-spell hooks."),
            new("starting_roster", new ListKind(new ReferenceKind("character")), false, "Optional pre-authored characters who start in the campaign's reserve roster, ready to be added at a tavern event."),
            new("roaming_auto_advance", new BooleanKind(), false, "Whether parties with a route take their turns as calendar time passes, by steps, waits, rests or travel alike (default true; set false when scripts drive roaming cadence via advance_roaming)."),
            new("roaming_turn_minutes", new NumberKind(), false, "Game minutes from one turn of a party with a route to the next, counted from the start of the game (more than 0; defaults to an hour). Set it to clock.minutes_per_step for parties that move once an exploration step."),
            new("wipe", new ObjectKind(
            [
                new("area", new ReferenceKind("area"), true, "The hub area to return to after a party wipe."),
                new("entry", new TextKind(), true, "The entry point in that hub area."),
                new("event", new ReferenceKind("event"), false, "Optional event to open immediately on return (for example a tavern event to assemble a rescue party)."),
                new("text", new TextKind(), false, "Optional narration shown when the fallen party is left in the dungeon."),
            ]), false, "Optional non-fatal party wipe policy: when the party loses a combat without an authored on_lose chain, defeated party members remain stranded at their dungeon cell and control returns to the town hub so a rescue party can recover them."),
            new("rendering", CampaignRenderingFieldKind, false, "Optional renderer features this campaign asks for (shadows, ambient occlusion, antialiasing), applied as the game's defaults when it starts; a player's own video options win."),
            new("atmosphere", AreaAtmosphereFieldKind, false, "Optional default environmental FX atmosphere (distance fog, bloom, wind, precipitation, ambient fx, ambient audio) inherited by areas that do not override each sub-block. Areas with continuous.indoor: true skip inherited fog/wind/precipitation unless they author their own; fog.mode: \"off\" disables inherited fog on any area."),
            new("camera", new ObjectKind(
            [
                .. Domains.WorldCameraConfig.FieldKind.Fields,
                new("fov", new NumberKind(), false, "Default vertical camera field of view in degrees (30 to 130; default 70, or 90 in fps controls mode)."),
                new("controls", new EnumKind(["standard", "fps"]), false, "Default continuous input profile for continuous areas without an explicit controls field (\"standard\" or \"fps\")."),
                new("movement_mode", new EnumKind(["free", "step"]), false, "Default continuous 3D movement mode: \"free\" (smooth continuous movement, the default) or \"step\" (classic step-based strides and turn increments)."),
                new("step_stride", new NumberKind(), false, "Horizontal stride distance in world units for step-based continuous movement (default 2.0)."),
                new("turn_step_degrees", new NumberKind(), false, "Yaw turn increment in degrees for step-based continuous movement (default 22.5)."),
                new("mouse_sensitivity", new NumberKind(), false, "Default pointer-lock mouse-look sensitivity in degrees per pixel (default 0.18)."),
                new("invert_y", new BooleanKind(), false, "Whether vertical mouse-look is inverted by default (default false)."),
                new("fps_viewmodel", new EnumKind(["sprite", "rigged_body", "headless_figure"]), false, "Default first-person viewmodel mode for continuous areas: \"sprite\" (default) or \"rigged_body\" / \"headless_figure\" (unified 3D headless body + socket-held weapon GLB)."),
            ]), false, "Optional campaign-wide world camera defaults (isometric/overhead/first_person presets, angles, zoom, input mapping, FOV, movement mode, and FPS mouse-look; `tales schema camera`). Overridden by an area's own camera or view."),
            new("journal", new ObjectKind(
            [
                new("verbose", new BooleanKind(), false, "If true, include low-level diagnostic movement pose, periodic calendar tick, and internal variable-change lines in the player Journal by default (default false)."),
            ]), false, "Optional default Journal presentation settings."),
            new("options", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), true, "Unique option identifier (lowercase letters, digits, underscores)."),
                new("label", new TextKind(), true, "Player-facing label shown in the Options menu's Modules tab."),
                new("description", new TextKind(), false, "Optional help text displayed beneath the control."),
                new("kind", new EnumKind(["toggle", "select", "range"]), true, "Control kind: \"toggle\", \"select\", or \"range\"."),
                new("default", new ScalarKind(), true, "Default value matching kind (boolean for toggle, choice value for select, number for range)."),
                new("min", new NumberKind(), false, "Minimum value for \"range\" options."),
                new("max", new NumberKind(), false, "Maximum value for \"range\" options."),
                new("step", new NumberKind(), false, "Optional step increment for \"range\" options."),
                new("choices", new ListKind(new ObjectKind(
                [
                    new("value", new TextKind(), true, "Stored value for this choice."),
                    new("label", new TextKind(), true, "Display label for this choice."),
                ])), false, "Choice entries for \"select\" options."),
                new("command", new TextKind(), false, "Optional play command dispatched when changed (supports {value} placeholder)."),
                new("script_state", new TextKind(), false, "Optional script state field name on this module updated whenever the option changes."),
                new("variable", new TextKind(), false, "Optional campaign variable ID updated whenever the option changes."),
            ])), false, "Optional declarative player options surfaced under the Options menu's Modules tab."),
            new("controls", new ObjectKind(
            [
                new("hide", new ListKind(new TextKind()), false, "Standard control IDs (or \"*\" for all unrequested defaults) hidden from the Options → Controls menu because they don't apply to this campaign. Standard IDs: move_forward, move_back, strafe_left, strafe_right, turn_left, turn_right, turn_around, look_up, look_down, sprint, jump, fly_up, fly_down, interact, look, primary_action, mouselook, pause_clock, superhot_toggle, pass_time, cycle_member, inventory, spellbook, character_sheet, map, workbench."),
                new("show", new ListKind(new TextKind()), false, "Optional standard control IDs force-shown in the Options → Controls menu even when auto-hidden by the current camera/clock mode."),
                new("extra", new ListKind(new ObjectKind(
                [
                    new("id", new TextKind(), true, "Unique control identifier (lowercase letters, digits, underscores)."),
                    new("label", new TextKind(), true, "Player-facing label shown in Options → Controls."),
                    new("category", new TextKind(), false, "Optional group heading in Options → Controls (default \"Module\")."),
                    new("default_key", new TextKind(), false, "Optional default KeyboardEvent.code (for example \"KeyZ\", \"KeyG\", \"F5\", or \"\" for unbound)."),
                    new("command", new TextKind(), false, "Play command dispatched on key press (for example \"undo\" or \"act meditate\"). Give command or hold_input."),
                    new("hold_input", new TextKind(), false, "Continuous held input name dispatched as `hold <name>` on keydown and `release <name>` on keyup (alternative to command)."),
                    new("description", new TextKind(), false, "Optional short help text shown beneath the control label."),
                ])), false, "Optional extra module-specific rebindable controls surfaced in Options → Controls."),
            ]), false, "Optional customization of the Options → Controls keybinding menu: hide irrelevant standard controls, force-show standard controls, or register extra module-specific rebindable controls."),
            new("title_screen", new ObjectKind(
            [
                new("title", new TextKind(), false, "Display title shown on the module's title screen (defaults to campaign.name)."),
                new("subtitle", new TextKind(), false, "Optional subtitle shown beneath the title or logo."),
                new("tagline", new TextKind(), false, "Optional short flavour line or version stamp shown on the title screen."),
                new("credits", new TextKind(), false, "Optional credits or about text surfaced via a Credits button on the title screen."),
                new("backdrop", new ReferenceKind("asset", "picture"), false, "Optional full-viewport background artwork (image, sheet, or looping WebM video asset)."),
                new("logo", new ReferenceKind("asset", "picture"), false, "Optional title logo picture asset displayed in place of the text heading."),
                new("music", new ReferenceKind("asset", "music"), false, "Optional looping music track played while the campaign title screen is open."),
                new("layout", new EnumKind(CampaignTitleScreen.Layouts), false, "Title menu framing over the backdrop: \"center\" (default), \"left\", or \"bottom\"."),
                new("labels", new MapKind(new TextKind(), new TextKind()), false, "Optional button label overrides (keys: continue, new_game, load_game, options, credits, back, start_game)."),
                new("hide", new ListKind(new TextKind()), false, "Optional built-in title menu items to hide: continue, new_game, load_game, options, credits, back."),
                new("quick_starts", new ListKind(new ObjectKind(
                [
                    new("id", new TextKind(), true, "Unique quick-start button identifier."),
                    new("label", new TextKind(), true, "Button label shown on the top-level title menu."),
                    new("description", new TextKind(), false, "Optional tooltip / subtitle describing this start mode."),
                    new("primary", new BooleanKind(), false, "If true, highlights this quick-start button as a primary call-to-action."),
                    new("options", new MapKind(new TextKind(), new ScalarKind()), false, "Preset values for title_screen.new_game.options applied when launching this mode directly."),
                ])), false, "Optional direct top-level mode launch buttons shown on the campaign title menu (each dispatches campaign-new-game with preset option overrides)."),
                new("new_game", new ObjectKind(
                [
                    new("title", new TextKind(), false, "Heading shown on the New Game setup panel (default \"New Game\")."),
                    new("allow_seed", new BooleanKind(), false, "Whether to offer a custom world seed input in the New Game setup panel (default false)."),
                    new("options", new ListKind(new ObjectKind(
                    [
                        new("id", new TextKind(), true, "Unique option identifier."),
                        new("label", new TextKind(), true, "Player-facing label in the New Game setup panel."),
                        new("description", new TextKind(), false, "Optional help text displayed beneath the control."),
                        new("kind", new EnumKind(CampaignTitleScreen.OptionKinds), true, "Control kind: \"toggle\", \"select\", \"range\", or \"text\"."),
                        new("default", new ScalarKind(), true, "Default value matching kind."),
                        new("min", new NumberKind(), false, "Minimum value for \"range\" options."),
                        new("max", new NumberKind(), false, "Maximum value for \"range\" options."),
                        new("step", new NumberKind(), false, "Optional step increment for \"range\" options."),
                        new("choices", new ListKind(new ObjectKind(
                        [
                            new("value", new TextKind(), true, "Stored value for this choice."),
                            new("label", new TextKind(), true, "Display label for this choice."),
                        ])), false, "Choice entries for \"select\" options."),
                        new("variable", new TextKind(), false, "Optional campaign variable ID initialized before campaign.intro runs."),
                        new("script_state", new TextKind(), false, "Optional script state field on this campaign module initialized before campaign.intro runs."),
                        new("command", new TextKind(), false, "Optional play command dispatched right after campaign start (supports {value} placeholder)."),
                    ])), false, "Optional pre-game options (difficulty, mode, name, etc.) configured before a new game starts."),
                ]), false, "Optional New Game setup step shown when the player clicks New Game."),
            ]), false, "Optional module-owned full-viewport title screen (backdrop, logo, music, Continue/New Game/Load/Options/Credits, and pre-game options)."),
            new("combat_presentation", new EnumKind(["tactical", "first_person", "side_view", "in_place"]), false, "Default combat framing for this campaign (\"tactical\", \"first_person\", \"side_view\" or \"in_place\"), overriding the combat definition's presentation when set."),
            new("first_person_backdrop", new EnumKind(["stage", "area"]), false, "Default backdrop mode for \"first_person\" combat (\"stage\" or \"area\"), overriding the combat definition's first_person_backdrop when set."),
            new("combat_layout", new EnumKind(["open", "from_area", "in_place"]), false, "Default battlefield layout source for encounters without explicit terrain/tilemap: \"open\" (default), \"from_area\" (project onto a detached arena), or \"in_place\" (seamless live-world combat sharing the exploration terrain, cube_objects, and voxel grid)."),
            new("fog_of_war", new EnumKind(["explored", "none"]), false, "Default map/minimap Fog of War mode for areas without an explicit fog_of_war field: \"explored\" (the default) or \"none\"."),
            new("sight_radius", new IntegerKind(), false, "Default positive sight radius in tiles (>= 1) for map Fog of War in areas without an explicit sight_radius or active lighting radius."),
            RustyTales.Core.Domains.Tactics.TacticsTypes.CellSlots("campaign"),
            new("clock", CampaignClockFieldKind, false, "The game clock: its fixed step, and the default mode (\"turn\" or \"real_time\") for areas without their own clock."),
            new("turn_mode", new EnumKind(["steps", "per_action"]), false, "Default exploration turn cadence for areas without turn_mode (\"steps\", the default, or \"per_action\" where every world-mutating player action or `pass` ticks actors once)."),
            RustyTales.Core.Domains.Tactics.TacticsFormations.CampaignField,
            new("import", new ObjectKind(
            [
                new("allow_higher_level", new BooleanKind(), false, "If true, characters imported from the stable or external files may keep levels above 1 (up to max_level when set). Without it or when false, imported characters are scaled down to level 1."),
                new("max_level", new IntegerKind(), false, "Optional maximum character level allowed on import when allow_higher_level is true; higher-level characters are scaled down to this level."),
            ]), false, "Policy for importing characters into this campaign from the player's ruleset stable or character files."),
        ],
        """
        {
          "type": "campaign",
          "id": "crypt",
          "name": "The Crypt",
          "start": { "area": "hall", "entry": "start" },
          "party": { "min": 1, "max": 6 },
          "rendering": { "shadows": true, "shadow_budget": 24, "ambient_occlusion": "screen_space", "antialiasing": "temporal" },
          "codex": [
            {
              "id": "crypt_quest",
              "category": "Quests",
              "title": "Cleanse the Crypt",
              "text": "Recover the silver seal and report back to the watch.",
              "done": "campaign.var.crypt_cleared",
              "steps": [
                { "text": "Recover the silver seal", "done": "carried(item.id == 'silver_seal') > 0" },
                { "text": "Return to the watch captain", "when": "carried(item.id == 'silver_seal') > 0", "done": "campaign.var.crypt_cleared" }
              ]
            }
          ]
        }
        """);

    public static DefinitionType Event { get; } = new(
        "event",
        "A step in an event chain. Its kind decides its other fields; `tales schema events` lists the kinds, including those registered domains add.",
        [
            new("kind", new EnumKind(EventTypes.All.Select(kind => kind.Name).ToList()), true, "What the event does."),
            new("opening_hours", Domains.ClockDomain.OpeningHoursFieldKind, false, "Optional calendar schedule gating entry to this service, residence, or event."),
        ],
        EventTypes.Text.Example);

    private static readonly ExpressionKind SceneGuard = new(ExprType.Boolean, Roots.Campaign | Roots.Area);
    private static readonly MapKind SceneSetMap = new(new ReferenceKind("variable"), new ExpressionKind(null, Roots.Campaign | Roots.Area));
    private static readonly ListKind SceneGiveList = new(new ObjectKind(
    [
        new("item", new ReferenceKind("item"), true, "The item to give."),
        new("count", new IntegerKind(), false, "How many copies, a positive whole number; defaults to 1."),
    ]));

    private static readonly ObjectKind SceneBranch = new(
    [
        new("when", SceneGuard, true, "Condition checked before the node runs."),
        new("goto", new TextKind(), false, "Local node ID in this scene to jump to when the condition holds."),
        new("event", new ReferenceKind("event"), false, "External event ID to run when the condition holds (alternative to goto)."),
    ]);

    private static readonly ObjectKind SceneChoice = new(
    [
        new("label", new TextKind(), true, "The option text shown to the player."),
        new("when", SceneGuard, false, "Offered only when this condition holds."),
        new("say", new TextKind(), false, "Optional spoken or narrated response before moving on."),
        new("speaker", new TextKind(), false, "Optional speaker override for this choice's say line (\"\" for narration)."),
        new("set", SceneSetMap, false, "Campaign or area variables to set when chosen."),
        new("give", SceneGiveList, false, "Items to give the party when chosen."),
        new("open", new TextKind(), false, "Door ID in the current area to unlock and open when chosen."),
        new("goto", new TextKind(), false, "Local node ID in this scene to continue to."),
        new("event", new ReferenceKind("event"), false, "External event (such as a shop, rest, combat, or another scene) to hand off to."),
        new("end", new TextKind(), false, "Ends the adventure with this closing text."),
    ]);

    private static readonly ObjectKind SceneAskEntry = new(
    [
        new("aliases", new ListKind(new TextKind()), false, "Additional keywords matched case-insensitively to this same topic."),
        new("when", SceneGuard, false, "Matched only while this condition holds."),
        new("requires", SceneGuard, false, "Optional prerequisite guard (checked alongside when; may read speaker_attitude(), topic_asked(), speaker_faction(), etc.)."),
        new("once", new BooleanKind(), false, "If true, this topic entry can only be asked once per speaker (recorded in persistent speaker memory)."),
        new("attitude_delta", new IntegerKind(), false, "Optional integer adjustment applied to the current speaker's persisted attitude when this topic is asked."),
        new("say", new TextKind(), false, "Spoken or narrated reply; words in [brackets] or matching other topic keywords unlock as clickable topic chips."),
        new("speaker", new TextKind(), false, "Optional speaker override for this reply (\"\" for narration)."),
        new("unlocks", new ListKind(new TextKind()), false, "Optional explicit extra topic keywords unlocked as clickable chips when this topic is asked."),
        new("set", SceneSetMap, false, "Campaign or area variables to set when this topic is asked."),
        new("give", SceneGiveList, false, "Items to give the party when this topic is asked."),
        new("open", new TextKind(), false, "Door ID in the current area to unlock and open when asked."),
        new("goto", new TextKind(), false, "Local node ID in this scene to run when asked (returns to the ask prompt afterwards unless exit is true or the node redirects/pauses)."),
        new("event", new ReferenceKind("event"), false, "External event (or another scene) to run when asked."),
        new("end", new TextKind(), false, "Ends the adventure with this closing text."),
        new("exit", new BooleanKind(), false, "If true, exits the conversation after running this topic instead of waiting for another keyword."),
    ]);

    private static readonly ObjectKind SceneAsk = new(
    [
        new("prompt", new TextKind(), false, "Prompt shown when waiting for a topic; defaults to the node's \"say\" line or \"What would you ask?\"."),
        new("speaker_id", new TextKind(), false, "Optional persistent speaker memory key (defaults to the character talked to)."),
        new("scripted", new BooleanKind(), false, "If true, input is handled by `dialogue.input` script hooks (allows zero static keywords/topic_tables and enables bare free-text input)."),
        new("allow_free_text", new BooleanKind(), false, "If true, players may type free-text replies directly without prefixing `ask `."),
        new("topic_tables", new ListKind(new ReferenceKind("topic-table")), false, "Optional reusable topic-table definitions merged with this node's keywords."),
        new("suggested", new ListKind(new TextKind()), false, "Starter topic chips offered immediately, for example [\"name\", \"job\", \"health\"]."),
        new("keywords", new MapKind(new TextKind(), SceneAskEntry), false, "Map of primary keyword -> reply/actions (case-insensitive). Optional when topic_tables or scripted is provided."),
        new("_default", SceneAskEntry, false, "Optional fallback reply/actions when the player asks an unknown keyword."),
        new("bye", SceneAskEntry, false, "Optional farewell reply/actions when the player says `bye` or `leave`."),
    ]);

    private static readonly ObjectKind SceneAnswer = new(
    [
        new("prompt", new TextKind(), false, "Optional prompt text shown to the player (defaults to the node's \"say\" line when omitted). Never leaks accepted answers."),
        new("answers", new ListKind(new TextKind()), true, "One or more accepted answers (normalized for case and whitespace)."),
        new("on_success", new TextKind(), false, "Local node ID on a matching answer."),
        new("on_success_event", new ReferenceKind("event"), false, "External event ID on a matching answer."),
        new("on_failure", new TextKind(), false, "Local node ID on a wrong answer."),
        new("on_failure_event", new ReferenceKind("event"), false, "External event ID on a wrong answer."),
        new("retry", new BooleanKind(), false, "If true, a wrong answer keeps the prompt open for another try."),
        new("failure_text", new TextKind(), false, "Optional narration emitted on a wrong answer."),
        new("allow_cancel", new BooleanKind(), false, "If true (default), the player may cancel with cancel/leave/bye."),
        new("on_cancel", new TextKind(), false, "Local node ID when cancelled."),
        new("on_cancel_event", new ReferenceKind("event"), false, "External event ID when cancelled."),
        new("cancel_text", new TextKind(), false, "Optional narration emitted when cancelled."),
    ]);

    private static readonly ObjectKind SceneBeat = new(
    [
        new("say", new TextKind(), false, "Narration or spoken line shown for this cutscene beat."),
        new("speaker", new TextKind(), false, "Optional speaker override for this beat (\"\" for narration)."),
        new("picture", new ReferenceKind("asset", "picture"), false, "Optional picture, animated sheet, video, or vignette shown for this beat."),
        new("sound", new ReferenceKind("asset", "sound"), false, "Optional one-shot sound played as this beat begins."),
        new("voice", new ReferenceKind("asset", "sound"), false, "Optional voice-over audio cue played as this beat begins (uses the sound slot when \"sound\" is omitted)."),
        new("music", new ReferenceKind("asset", "music"), false, "Optional music track started as this beat begins."),
        new("duration", new NumberKind(), false, "Optional suggested display duration in seconds (> 0) for timed cutscene stepping."),
        new("transition", new EnumKind(["fade", "cut"]), false, "Optional beat transition style: \"fade\" (default) or \"cut\"."),
        new("continue_label", new TextKind(), false, "Optional label for the advance choice (default \"Continue\")."),
    ]);

    private static readonly ObjectKind SceneNode = new(
    [
        new("branch", new ListKind(SceneBranch), false, "Conditional redirects checked first, in order; if none match, the rest of the node runs."),
        new("beats", new ListKind(SceneBeat), false, "Optional ordered multi-beat cutscene sequence (each beat shows its picture/sheet/vignette, text, speaker, sound/voice, and music and pauses to advance or skip before continuing to the rest of the node)."),
        new("skippable", new BooleanKind(), false, "With \"beats\": whether a \"Skip\" option is offered to jump past remaining beats (default true)."),
        new("say", new TextKind(), false, "Text shown to the party; prefixed with speaker when one is set."),
        new("speaker", new TextKind(), false, "Overrides the scene's default speaker for this node (use \"\" for narration)."),
        new("picture", new ReferenceKind("asset", "picture"), false, "Picture shown when this node runs."),
        new("sound", new ReferenceKind("asset", "sound"), false, "One-shot sound played when this node runs."),
        new("music", new ReferenceKind("asset", "music"), false, "Looping music started when this node runs."),
        new("set", SceneSetMap, false, "Campaign or area variables to set, in property order."),
        new("give", SceneGiveList, false, "Items to give the party, in order."),
        new("take", new ObjectKind(
        [
            new("item", new ReferenceKind("item"), true, "The item to take."),
            new("count", new IntegerKind(), false, "How many copies; defaults to 1."),
            new("on_refused", new TextKind(), false, "Local node ID when the party lacks enough copies."),
            new("on_refused_event", new ReferenceKind("event"), false, "External event ID when the party lacks enough copies."),
        ]), false, "Takes copies of an item from the party before continuing."),
        new("open", new TextKind(), false, "Door ID in the current area to unlock and open."),
        new("xp", new ObjectKind(
        [
            new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), true, "Experience awarded."),
            new("each", new BooleanKind(), false, "If true, every character gets the full amount."),
            new("text", new TextKind(), false, "Optional text shown with the award."),
        ]), false, "Awards experience to the party."),
        new("treasure", new ObjectKind(
        [
            new("currency", new ReferenceKind("currency"), false, "Currency found (required with amount)."),
            new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Currency amount expression."),
            new("items", new ListKind(new ReferenceKind("item")), false, "Items found."),
            new("unidentified", new BooleanKind(), false, "If true, found items with unknown_name start unidentified."),
            new("loot_table", new ReferenceKind("loot-table"), false, "Optional reusable weighted loot table to roll."),
            new("from_combat", new BooleanKind(), false, "If true, claims deferred loot tables from a preceding combat with defer_loot: true."),
        ]), false, "Awards currency and/or items."),
        new("prompt", new TextKind(), false, "Question shown above choices. Required with choices when effects run between say and choices, or when say is omitted."),
        new("choices", new ListKind(SceneChoice), false, "Player dialogue or action options; at least one choice must omit \"when\"."),
        new("ask", SceneAsk, false, "Ultima-style keyword/topic dialogue prompt (`ask <keyword>`, `bye`); starter and discovered keywords appear as clickable chips in the Game UI."),
        new("answer", SceneAnswer, false, "Typed free-text prompt (`answer <text>`, `cancel`) that normalizes case/whitespace, compares against accepted answers without leaking hints, and branches to local nodes or external events."),
        new("check", new ObjectKind(
        [
            new("check", new ReferenceKind("check"), true, "Ruleset check to roll."),
            new("member", new MemberSelectorKind(AllowChoose: true, AllowSelected: true), false, "1-based party member who rolls, \"choose\" to prompt the player to pick a member, or \"selected\" to reuse the last chosen member; defaults to 1."),
            new("prompt", new TextKind(), false, "Optional prompt shown when member is \"choose\"."),
            new("spell", new ReferenceKind("spell"), false, "Optional spell the chosen member must know and pay the cost of before rolling."),
            new("modifier", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional extra modifier."),
            new("on_success", new TextKind(), false, "Local node ID on success."),
            new("on_success_event", new ReferenceKind("event"), false, "External event ID on success."),
            new("on_failure", new TextKind(), false, "Local node ID on failure."),
            new("on_failure_event", new ReferenceKind("event"), false, "External event ID on failure."),
        ]), false, "Skill or attribute check branching to local nodes or external events."),
        new("combat", new ObjectKind(
        [
            new("encounter", new ReferenceKind("encounter"), true, "Encounter to fight."),
            new("combat", new ReferenceKind("combat"), false, "Combat definition (when the module set has more than one)."),
            new("defer_loot", new BooleanKind(), false, "If true, defers encounter and character loot_table drops to a downstream treasure with from_combat: true."),
            new("on_win", new TextKind(), false, "Local node ID after a win."),
            new("on_win_event", new ReferenceKind("event"), false, "External event ID after a win."),
            new("on_lose", new TextKind(), false, "Local node ID after a loss."),
            new("on_lose_event", new ReferenceKind("event"), false, "External event ID after a loss."),
            new("on_flee", new TextKind(), false, "Local node ID after fleeing."),
            new("on_flee_event", new ReferenceKind("event"), false, "External event ID after fleeing."),
            new("on_surrender", new TextKind(), false, "Local node ID after surrender."),
            new("on_surrender_event", new ReferenceKind("event"), false, "External event ID after surrender."),
        ]), false, "Combat encounter branching to local nodes or external events."),
        new("teleport", new ObjectKind(
        [
            new("area", new ReferenceKind("area"), true, "Destination area."),
            new("entry", new TextKind(), true, "Named entry point in that area."),
            new("goto", new TextKind(), false, "Local node ID to continue to after teleporting."),
            new("event", new ReferenceKind("event"), false, "External event ID to continue to after teleporting."),
        ]), false, "Moves the party to an area entry point."),
        new("goto", new TextKind(), false, "Local node ID in this scene to continue to."),
        new("event", new ReferenceKind("event"), false, "External event ID (such as a shop, rest, temple, or another scene) to hand off to."),
        new("end", new TextKind(), false, "Ends the adventure with this closing text."),
    ]);

    public static DefinitionType Scene { get; } = new(
        "scene",
        "A compact, self-contained multi-step scene or character dialogue graph. Lowers deterministically into validated campaign events under its own ID so areas, menus, and other scenes reference it like any event, while statically checking node reachability, unguarded menus, and exact scene JSON paths.",
        [
            new("speaker", new TextKind(), false, "Optional default speaker name prefixed to \"say\" lines in this scene."),
            new("picture", new ReferenceKind("asset", "picture"), false, "Optional default picture shown when the scene starts."),
            new("start", new TextKind(), true, "ID of the entry node in \"nodes\"."),
            new("nodes", new MapKind(new TextKind(), SceneNode), true, "Named scene nodes (valid local IDs). Every node must be reachable from start."),
        ],
        """
        {
          "type": "scene",
          "id": "innkeeper",
          "speaker": "Bram",
          "start": "greet",
          "nodes": {
            "greet": {
              "say": "Welcome to the Hearth. What can I do for you?",
              "choices": [
                { "label": "Ask for rumors", "say": "Strange lights were seen by the old tower.", "goto": "greet" },
                { "label": "Leave", "say": "Safe travels." }
              ]
            }
          }
        }
        """);

    /// <summary>The theme colours a skin may set.</summary>
    public static IReadOnlyList<string> SkinColors { get; } =
        ["background", "text", "muted", "accent", "border", "inset", "button", "button_text", "page", "page_text", "page_accent", "page_link"];

    private static readonly ObjectKind NineSlice = new(
    [
        new("picture", new ReferenceKind("asset", "border"), true, "The image, cut into nine: corners stay as drawn, edges and middle stretch."),
        new("slice", new IntegerKind(), true, "How many pixels in from each edge the cuts are; under half the image's width and height."),
    ]);

    public static DefinitionType Skin { get; } = new(
        "skin",
        "How the Game's panels look: theme colours and pictures, in an assets or campaign module. A campaign names its skin; "
        + "the player may pick any installed one instead. Skins restyle the panels and may set their proportions; they don't change what the panels do.",
        [
            new("name", new TextKind(), true, "Display name in the skin chooser."),
            new("colors", new MapKind(new TextKind(), new TextKind()), false,
                "Theme colours as #rgb, #rrggbb or #rrggbbaa, by name: " + string.Join(", ", SkinColors) + ". Any left out keep the Game's own."),
            new("panel", new ReferenceKind("asset", "picture"), false, "A picture tiled behind the panels."),
            new("frame", NineSlice, false, "A border drawn around the panels."),
            new("button", NineSlice, false, "The face of every button."),
            new("title", new ReferenceKind("asset", "picture"), false, "Art shown at the top of the panels in place of the product's name."),
            new("body_font", new ReferenceKind("asset", "font"), false, "Optional custom font asset for panel body copy and journal prose (falls back to system serif/sans when omitted)."),
            new("heading_font", new ReferenceKind("asset", "font"), false, "Optional custom display font asset for panel titles, sheet headings, and banners (falls back to body_font/system)."),
            new("mono_font", new ReferenceKind("asset", "font"), false, "Optional custom monospace font asset for numbers, dice readouts, and the console (falls back to system monospace)."),
            new("reticle", new ReferenceKind("asset", "picture"), false, "Optional themeable targeting reticle graphic overlaid on combat targets."),
            new("cursor", new ReferenceKind("asset", "picture"), false, "Optional themeable tactical tile cursor / AoE highlight graphic."),
            new("marker", new ReferenceKind("asset", "picture"), false, "Optional themeable minimap / compass marker graphic."),
            new("minimap_shape", new EnumKind(["square", "circle"]), false, "Optional minimap frame shape for HUD layouts: \"square\" (default, edge-to-edge full-fill square) or \"circle\" (true borderless circular bezel, excluding rectangular border-image)."),
            new("minimap_bezel", new ReferenceKind("asset", "picture"), false, "Optional transparent PNG bezel overlaid around the minimap container (works with both square and circle minimap_shape; pointer-events: none)."),
            new("hud_chrome", NineSlice, false, "Optional nine-slice ornamental chrome border applied to bottom cutout HUD clusters."),
            new("hud_backdrop_opacity", new NumberKind(), false, "Optional translucent backdrop opacity (0.0 to 1.0) for cutout HUD clusters over the 3D/2D viewport."),
            new("hud_flank_left", new ReferenceKind("asset", "picture"), false, "Optional sculpted decorative art asset anchored flush to the left side of the bottom-center portraits+hotbar cluster (pointer-events: none)."),
            new("hud_flank_right", new ReferenceKind("asset", "picture"), false, "Optional sculpted decorative art asset anchored flush to the right side of the bottom-center portraits+hotbar cluster (pointer-events: none)."),
            new("hud_center_cap", new ReferenceKind("asset", "picture"), false, "Optional ornamental crest or header trim anchored along the top of the bottom-center portraits+hotbar cluster (pointer-events: none)."),
            new("hud_divider", new ReferenceKind("asset", "picture"), false, "Optional ornamental divider strip drawn between the portrait strip and the hotbar (pointer-events: none)."),
            new("portrait_frame", new PortraitFrameFieldKind(new ReferenceKind("asset", "picture"), NineSlice), false, "Optional ornamental frame overlaid around each party portrait card: either a whole picture/SVG asset ID or a { picture, slice } nine-slice object (pointer-events: none)."),
            new("portrait_active_frame", new PortraitFrameFieldKind(new ReferenceKind("asset", "picture"), NineSlice), false, "Optional ornamental frame overlaid around the active selected party portrait card (suppresses the default flat CSS outline): either a whole picture/SVG asset ID or a { picture, slice } nine-slice object (pointer-events: none)."),
            new("hotbar_slot", NineSlice, false, "Optional nine-slice forged socket chrome applied to hotbar slots."),
            new("hotbar_slot_active", NineSlice, false, "Optional nine-slice hover/active socket chrome applied to hovered or active hotbar slots."),
            new("spellbook_background", new ReferenceKind("asset", "picture"), false, "Optional textured background surface image for the Spellbook drawer."),
            new("inventory_background", new ReferenceKind("asset", "picture"), false, "Optional textured background surface image for the Inventory drawer."),
            new("journal_background", new ReferenceKind("asset", "picture"), false, "Optional textured background surface image for the Journal / log panel."),
            new("spell_schools", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), true, "School ID matching spell.school."),
                new("name", new TextKind(), true, "Display label for the Spellbook school tab."),
                new("color", new TextKind(), false, "Optional accent color (#rgb or #rrggbb) for the school tab and badges."),
                new("icon", new ReferenceKind("asset", "picture"), false, "Optional school icon asset."),
                new("page", new ReferenceKind("asset", "picture"), false, "Optional per-school parchment/page backdrop image swapped into the Spellbook body when this school tab is active."),
            ])), false, "Optional ordered spell school metadata (tab order, display names, accent colors, icons, and optional per-school page backdrops) for the Spellbook UI."),
            new("layout", new SkinLayoutFieldKind(new ObjectKind(SkinLayout.Parts.Select(part => new Field(
                part.Name, new NumberKind(), false, $"{part.Description}; {part.Minimum} to {part.Maximum}, {part.Default} when left out."))
                .Append(new Field("preset", new EnumKind(SkinLayout.Presets), false, "UI layout preset: \"classic\" (default Gold Box framed panels), \"full_viewport\" (full-screen 3D viewport with compact bottom FPS status bar and modal overlays), \"fps_bar\" (full-screen 3D viewport over a retro FPS bottom bar with live reactive leader portrait, big vital/track counters, and arms strip), or \"widescreen_bar\" (full-bleed viewport behind bottom-anchored cutout HUD clusters: left log/console, center horizontal party portraits over hotbar, right minimap/clock/controls)."))
                .Append(new Field("right_stack", new EnumKind(SkinLayout.RightStacks), false, "Right-column stack order in widescreen_bar: \"status_top\" (default: status above map+controls), \"status_bottom\" (map+controls above status, pinning status flush bottom-right), or \"map_bottom_right\" (controls over status on the left of a full-height bottom-right minimap)."))
                .Append(new Field("right_map_side", new EnumKind(SkinLayout.RightMapSides), false, "Horizontal position of the minimap relative to controls in widescreen_bar: \"left\" (default: map | controls) or \"right\" (controls | map, anchoring the minimap to the right edge)."))
                .Append(new Field("show_controls", new BooleanKind(), false, "Whether to display the bottom-right .gb-controls box in widescreen_bar (default true). Set false for keyboard/order-driven crawlers so the minimap and status sit flush bottom-right."))
                .Append(new Field("show_hotbar", new BooleanKind(), false, "Whether to display the built-in per-character [1]..[0] .gb-hotbar inside .gb-bottom-hotbar-dock (default true). Set false to render only active dock: \"bottom_hotbar\" module panels."))
                .Append(new Field("show_portraits", new BooleanKind(), false, "Whether to display the default linear .gb-portraits strip inside .gb-center-hud in widescreen_bar (default true). Set false when replacing the center HUD with a dock: \"center_hud\" module panel."))
                .ToList())), false,
                "The panels' layout preset (\"classic\", \"full_viewport\", \"fps_bar\", or \"widescreen_bar\") or proportions object (with optional \"preset\", \"right_stack\", \"right_map_side\", \"show_controls\", \"show_hotbar\", \"show_portraits\", \"map_scale\", and \"log_text_scale\"). Any proportions left out keep the Game's own; the player's own layout overrides them."),
            new("sounds", SkinSoundsFieldKind, false, "Optional UI sound cues (click, menu_open, menu_close, buy, sell, page_turn, refuse) played on the UI audio bus while this skin is active."),
        ],
        """
        {
          "type": "skin",
          "id": "stone",
          "name": "Crypt stone",
          "colors": { "background": "#141318e8", "text": "#e6e0d4", "accent": "#e8b04a" },
          "panel": "crypt-art:stone_tile",
          "frame": { "picture": "crypt-art:stone_frame", "slice": 8 },
          "button": { "picture": "crypt-art:stone_button", "slice": 4 },
          "layout": { "log_share": 0.42, "text_scale": 1.1 }
        }
        """);
}
