using System.Buffers.Binary;
using System.Text.Json;
using Rusty.Engine;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Resolves logical part names (from <c>figure.parts</c>, embedded <c>asset.extras.parabot.parts</c>,
/// standard humanoid/Mixamo aliases, or direct joint names) into Engine <see cref="JointOverride.LocalScale"/>
/// pose overrides so rigged figures can hide limbs, armor, or first-person heads without reloading meshes (#11961, #11962).
/// </summary>
internal static class FigurePartMask
{
    private static readonly Dictionary<string, string[]> StandardAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["head"] = ["mixamorig:Head", "Head", "head"],
        ["neck"] = ["mixamorig:Neck", "Neck", "neck"],
        ["right_arm"] = ["mixamorig:RightArm", "RightArm", "upperarm_r", "arm_upper_r"],
        ["arm_upper_r"] = ["mixamorig:RightArm", "RightArm", "upperarm_r"],
        ["left_arm"] = ["mixamorig:LeftArm", "LeftArm", "upperarm_l", "arm_upper_l"],
        ["arm_upper_l"] = ["mixamorig:LeftArm", "LeftArm", "upperarm_l"],
        ["right_forearm"] = ["mixamorig:RightForeArm", "RightForeArm", "lowerarm_r", "arm_lower_r"],
        ["arm_lower_r"] = ["mixamorig:RightForeArm", "RightForeArm", "lowerarm_r"],
        ["left_forearm"] = ["mixamorig:LeftForeArm", "LeftForeArm", "lowerarm_l", "arm_lower_l"],
        ["arm_lower_l"] = ["mixamorig:LeftForeArm", "LeftForeArm", "lowerarm_l"],
        ["right_hand"] = ["mixamorig:RightHand", "RightHand", "hand_r"],
        ["hand_r"] = ["mixamorig:RightHand", "RightHand", "hand_r"],
        ["left_hand"] = ["mixamorig:LeftHand", "LeftHand", "hand_l"],
        ["hand_l"] = ["mixamorig:LeftHand", "LeftHand", "hand_l"],
        ["right_leg"] = ["mixamorig:RightUpLeg", "RightUpLeg", "thigh_r", "leg_upper_r"],
        ["leg_upper_r"] = ["mixamorig:RightUpLeg", "RightUpLeg", "thigh_r"],
        ["left_leg"] = ["mixamorig:LeftUpLeg", "LeftUpLeg", "thigh_l", "leg_upper_l"],
        ["leg_upper_l"] = ["mixamorig:LeftUpLeg", "LeftUpLeg", "thigh_l"],
        ["right_shin"] = ["mixamorig:RightLeg", "RightLeg", "calf_r", "leg_lower_r"],
        ["leg_lower_r"] = ["mixamorig:RightLeg", "RightLeg", "calf_r"],
        ["left_shin"] = ["mixamorig:LeftLeg", "LeftLeg", "calf_l", "leg_lower_l"],
        ["leg_lower_l"] = ["mixamorig:LeftLeg", "LeftLeg", "calf_l"],
        ["right_foot"] = ["mixamorig:RightFoot", "RightFoot", "foot_r"],
        ["foot_r"] = ["mixamorig:RightFoot", "RightFoot", "foot_r"],
        ["left_foot"] = ["mixamorig:LeftFoot", "LeftFoot", "foot_l"],
        ["foot_l"] = ["mixamorig:LeftFoot", "LeftFoot", "foot_l"],
        ["right_shoulder"] = ["mixamorig:RightShoulder", "RightShoulder", "clavicle_r"],
        ["left_shoulder"] = ["mixamorig:LeftShoulder", "LeftShoulder", "clavicle_l"],
    };

    /// <summary>
    /// Reads optional <c>asset.extras.parabot.parts[]</c> mappings (part name, slot, and partId -> bone name)
    /// from a binary glTF (.glb) header. Returns empty when no parabot manifest is embedded.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReadParabotPartBones(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 20 || !bytes[..4].SequenceEqual("glTF"u8) || !bytes[16..20].SequenceEqual("JSON"u8))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
        if (length > (uint)(bytes.Length - 20))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        using JsonDocument document = JsonDocument.Parse(bytes.Slice(20, (int)length).ToArray());
        if (!document.RootElement.TryGetProperty("asset", out JsonElement asset)
            || !asset.TryGetProperty("extras", out JsonElement extras)
            || !extras.TryGetProperty("parabot", out JsonElement parabot)
            || !parabot.TryGetProperty("parts", out JsonElement parts)
            || parts.ValueKind != JsonValueKind.Array)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement part in parts.EnumerateArray())
        {
            if (!part.TryGetProperty("bone", out JsonElement boneEl) || boneEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string bone = boneEl.GetString()!;
            if (part.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nameEl.GetString()))
            {
                map.TryAdd(nameEl.GetString()!, bone);
            }

            if (part.TryGetProperty("slot", out JsonElement slotEl) && slotEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(slotEl.GetString()))
            {
                map.TryAdd(slotEl.GetString()!, bone);
            }

            if (part.TryGetProperty("partId", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out int partId))
            {
                map.TryAdd(partId.ToString(), bone);
            }
        }

        return map;
    }

    /// <summary>Builds <see cref="JointOverride.LocalScale"/> collapse overrides (scale 0) for every resolved hidden part.</summary>
    public static JointOverride[] BuildCollapseOverrides(
        IReadOnlyList<string> joints,
        IReadOnlyDictionary<string, string>? authoredParts,
        IReadOnlyDictionary<string, string>? parabotParts,
        IReadOnlySet<string> hiddenParts)
    {
        if (hiddenParts.Count == 0 || joints.Count == 0)
        {
            return [];
        }

        HashSet<uint> collapsed = [];
        foreach (string requested in hiddenParts)
        {
            int index = ResolveJointIndex(joints, authoredParts, parabotParts, requested);
            if (index >= 0)
            {
                collapsed.Add((uint)index);
            }
        }

        if (collapsed.Count == 0)
        {
            return [];
        }

        JointOverride[] overrides = new JointOverride[collapsed.Count];
        int outIdx = 0;
        foreach (uint jointIndex in collapsed.Order())
        {
            overrides[outIdx++] = JointOverride.LocalScale(jointIndex, 0f, 1f);
        }

        return overrides;
    }

    private static int ResolveJointIndex(
        IReadOnlyList<string> joints,
        IReadOnlyDictionary<string, string>? authoredParts,
        IReadOnlyDictionary<string, string>? parabotParts,
        string partName)
    {
        if (authoredParts is not null && authoredParts.TryGetValue(partName, out string? authoredBone))
        {
            int idx = IndexOfJoint(joints, authoredBone);
            if (idx >= 0)
            {
                return idx;
            }
        }

        if (parabotParts is not null && parabotParts.TryGetValue(partName, out string? parabotBone))
        {
            int idx = IndexOfJoint(joints, parabotBone);
            if (idx >= 0)
            {
                return idx;
            }
        }

        int direct = IndexOfJoint(joints, partName);
        if (direct >= 0)
        {
            return direct;
        }

        if (StandardAliases.TryGetValue(partName, out string[]? aliases))
        {
            foreach (string alias in aliases)
            {
                int idx = IndexOfJoint(joints, alias);
                if (idx >= 0)
                {
                    return idx;
                }
            }
        }

        return -1;
    }

    private static int IndexOfJoint(IReadOnlyList<string> joints, string name)
    {
        for (int i = 0; i < joints.Count; i++)
        {
            if (string.Equals(joints[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }
}
