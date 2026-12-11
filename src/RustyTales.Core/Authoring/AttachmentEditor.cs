using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Authoring;

/// <summary>Direct-fix adjustments applied to a standalone <c>attachment</c> definition on disk.</summary>
public sealed record AttachmentNudge(
    string? Socket = null,
    double[]? Offset = null,
    double[]? Rotation = null,
    double? Scale = null,
    double[]? Pivot = null,
    double? Height = null,
    string? HandPose = null,
    string? Fx = null,
    bool ClearFx = false,
    double[]? FxOffset = null);

/// <summary>
/// Reads and updates a module's <c>attachment</c> definition JSON in place
/// (whether the file holds a single object or an array of definitions). Shared
/// by <c>tales attachment nudge</c> and Workbench's <c>POST /api/attachments/nudge</c>.
/// </summary>
public static class AttachmentEditor
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>Applies <paramref name="nudge"/> to attachment <paramref name="localId"/> in <paramref name="filePath"/>; returns null on success or an error message.</summary>
    public static string? Nudge(string filePath, string localId, AttachmentNudge nudge)
    {
        if (!File.Exists(filePath))
        {
            return $"Attachment definition file does not exist: {filePath}";
        }

        if (nudge.Socket is string socket && !DefinitionIds.IsValid(socket))
        {
            return $"'{socket}' is not a valid socket ID ({DefinitionIds.FormatDescription}).";
        }

        if (nudge.Offset is { Length: not 3 })
        {
            return "offset must be a 3-number array [x, y, z].";
        }

        if (nudge.Rotation is { Length: not 3 })
        {
            return "rotation must be a 3-number array [pitch, yaw, roll] in degrees.";
        }

        if (nudge.Scale is double sc && (double.IsNaN(sc) || sc <= 0))
        {
            return "scale must be a positive number.";
        }

        if (nudge.Height is double h && (double.IsNaN(h) || h <= 0))
        {
            return "height must be a positive number.";
        }

        if (nudge.Pivot is { } piv && (piv.Length != 2 || piv[0] < 0 || piv[0] > 1 || piv[1] < 0 || piv[1] > 1))
        {
            return "pivot must be [u, v] with each component in 0..1.";
        }

        if (nudge.FxOffset is { Length: not 3 })
        {
            return "fx_offset must be a 3-number array [x, y, z].";
        }

        if (nudge.HandPose is string hp && !DefinitionTypes.AttachmentHandPoses.Contains(hp))
        {
            return $"hand_pose must be one of {string.Join(", ", DefinitionTypes.AttachmentHandPoses)}.";
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(filePath));
        }
        catch (JsonException exception)
        {
            return $"Invalid JSON in {filePath}: {exception.Message}";
        }

        JsonObject? target = FindAttachmentObject(root, localId);
        if (target is null)
        {
            return $"Could not find attachment '{localId}' in {filePath}.";
        }

        if (nudge.Socket is not null)
        {
            target["socket"] = nudge.Socket;
        }

        if (nudge.Offset is not null)
        {
            target["offset"] = RoundArray(nudge.Offset);
        }

        if (nudge.Rotation is not null)
        {
            target["rotation"] = RoundArray(nudge.Rotation);
        }

        if (nudge.Scale is double scale)
        {
            target["scale"] = Math.Round(scale, 4);
        }

        if (nudge.Pivot is not null)
        {
            target["pivot"] = RoundArray(nudge.Pivot);
        }

        if (nudge.Height is double height)
        {
            target["height"] = Math.Round(height, 4);
        }

        if (nudge.HandPose is not null)
        {
            target["hand_pose"] = nudge.HandPose;
        }

        if (nudge.ClearFx)
        {
            target.Remove("fx");
        }
        else if (nudge.Fx is not null)
        {
            target["fx"] = nudge.Fx;
        }

        if (nudge.FxOffset is not null)
        {
            target["fx_offset"] = RoundArray(nudge.FxOffset);
        }

        File.WriteAllText(filePath, root!.ToJsonString(WriteOptions) + Environment.NewLine);
        return null;
    }

    private static JsonObject? FindAttachmentObject(JsonNode? root, string localId)
    {
        if (root is JsonObject single && Matches(single, localId))
        {
            return single;
        }

        if (root is JsonArray list)
        {
            foreach (JsonNode? item in list)
            {
                if (item is JsonObject obj && Matches(obj, localId))
                {
                    return obj;
                }
            }
        }

        return null;
    }

    private static bool Matches(JsonObject obj, string localId) =>
        string.Equals(obj["type"]?.GetValue<string>(), "attachment", StringComparison.Ordinal)
        && string.Equals(obj["id"]?.GetValue<string>(), localId, StringComparison.Ordinal);

    private static JsonArray RoundArray(double[] values) =>
        new(values.Select(v => (JsonNode)JsonValue.Create(Math.Round(v, 4))).ToArray());
}
