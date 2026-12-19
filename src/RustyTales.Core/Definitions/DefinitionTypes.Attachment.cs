using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    /// <summary>Standard character socket names mapped onto VDTM skeletons and 2D sprite figure anchors.</summary>
    public static IReadOnlyList<string> StandardSockets { get; } = ["hand_r", "hand_l", "back", "head", "waist", "offhand", "weapon_r", "weapon_l"];

    /// <summary>VDTM hand pose overrides when a character holds an attachment.</summary>
    public static IReadOnlyList<string> AttachmentHandPoses { get; } = ["auto", "fist", "open", "hidden"];

    public static DefinitionType Attachment { get; } = new(
        "attachment",
        "A standalone attachable equipment or held-prop asset (weapon, shield, torch, staff, lantern) mounted dynamically onto character rig sockets (VDTM 3D sockets or 2D sprite figure anchors) without re-baking character/wardrobe rigs. "
        + "Lives in assets, extension or campaign modules (never rulesets) and is bound to ruleset items via item \"figure\" definitions (\"attachment\" or \"attachments\"). "
        + "Provide exactly one visual medium: \"sprite\" (2D image/sheet asset), \"mesh\" (static binary glTF .glb), or \"vdtm\" (.vdtm descriptor).",
        [
            new("name", new TextKind(), false, "Display name shown in authoring tools and Workbench."),
            new("socket", new TextKind(), true, $"Logical character socket name ({DefinitionIds.FormatDescription}), for example \"hand_r\", \"hand_l\", \"back\", \"head\" or \"waist\"."),
            new("sprite", new ReferenceKind("asset", "picture"), false, "2D image or animated sheet asset drawn at the socket (mutually exclusive with mesh and vdtm)."),
            new("mesh", new TextKind(), false, "Module-relative path to a static binary glTF (.glb) mesh outside source/ mounted on the socket (mutually exclusive with sprite and vdtm)."),
            new("vdtm", new TextKind(), false, "Module-relative path to a .vdtm descriptor outside source/ mounted on the socket (mutually exclusive with sprite and mesh)."),
            new("height", new NumberKind(), false, "Nominal height in world cells for sprite attachments (> 0; defaults to 0.45)."),
            new("pivot", new ListKind(new NumberKind(), 2), false, "Normalized [u, v] grip pivot on a sprite attachment (0..1; defaults to [0.5, 0.25], near the hilt/grip)."),
            new("offset", new ListKind(new NumberKind(), 3), false, "[x, y, z] local grip offset from the socket in cells/metres (defaults to [0, 0, 0])."),
            new("rotation", new ListKind(new NumberKind(), 3), false, "[pitch, yaw, roll] local rotation in degrees (defaults to [0, 0, 0])."),
            new("scale", new NumberKind(), false, "Uniform scale multiplier (> 0; defaults to 1.0)."),
            new("hand_pose", new EnumKind(AttachmentHandPoses), false, "VDTM hand pose override while holding this attachment: \"auto\" (default: fist for hand sockets), \"fist\", \"open\", or \"hidden\"."),
            new("tint", new TextKind(), false, "Optional hex tint color (#rgb, #rrggbb or #rrggbbaa)."),
            new("keep_colors", new BooleanKind(), false, "A mesh attachment keeps its own material colours instead of taking the wearer's palette (true for scavenged or enemy-coloured gear). Without it, each of the mesh's glTF materials in a palette zone (named \"primary\" or \"primary.<anything>\") takes the colour the wearer's figure paints that zone; see figure \"palette\" in `tales schema asset`."),
            new("fx", new ReferenceKind("fx"), false, "Optional looping fx overlay mounted on this attachment (weapon enchantment flame/frost/holy glow, lit torch embers)."),
            new("fx_offset", new ListKind(new NumberKind(), 3), false, "[x, y, z] local offset from the attachment anchor to its fx overlay (for example along the blade; defaults to [0, 0.18, 0])."),
        ],
        """
        {
          "type": "attachment",
          "id": "flaming_broadsword",
          "name": "Flaming Broadsword",
          "socket": "hand_r",
          "sprite": "wizardry-art:broadsword_sprite",
          "height": 0.52,
          "pivot": [0.5, 0.22],
          "offset": [0.02, 0.04, 0.0],
          "rotation": [0, 0, -28],
          "scale": 1.0,
          "fx": "wizardry-art:blade_flame",
          "fx_offset": [0.0, 0.22, 0.0]
        }
        """);
}
