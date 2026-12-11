using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    private void CheckAttachment(Definition attachment)
    {
        ModuleKind kind = _manifests[attachment.Module].Kind;
        if (kind == ModuleKind.Ruleset)
        {
            Error(attachment, "attachment.module", "$", $"Attachments are art, so they live in assets, extension or campaign modules; '{attachment.Module}' is a {ModuleKinds.Name(kind)}.");
        }

        JsonElement json = attachment.Json;
        string socket = json.GetProperty("socket").GetString()!;
        if (!DefinitionIds.IsValid(socket))
        {
            Error(attachment, "attachment.socket", "$.socket", $"'{socket}' is not a valid socket ID ({DefinitionIds.FormatDescription}), for example \"hand_r\", \"hand_l\" or \"back\".");
        }

        bool hasSprite = json.TryGetProperty("sprite", out _);
        bool hasMesh = json.TryGetProperty("mesh", out JsonElement meshEl);
        bool hasVdtm = json.TryGetProperty("vdtm", out JsonElement vdtmEl);
        int mediaCount = (hasSprite ? 1 : 0) + (hasMesh ? 1 : 0) + (hasVdtm ? 1 : 0);
        if (mediaCount != 1)
        {
            Error(attachment, "attachment.media", "$", "An attachment must specify exactly one visual medium: \"sprite\", \"mesh\" (.glb), or \"vdtm\" (.vdtm).");
        }

        if (hasSprite && _rules.References.TryGetValue((attachment, "$.sprite"), out Definition? spriteAsset) && Media.MediaOf(spriteAsset) == "video")
        {
            Error(attachment, "attachment.media", "$.sprite", $"{spriteAsset.QualifiedId} is a video; attachment sprites must be an image or sheet.");
        }

        if (hasMesh)
        {
            CheckAttachmentBinaryFile(attachment, meshEl.GetString()!, "$.mesh", ".glb", "glTF", "attachment.mesh");
        }

        if (hasVdtm)
        {
            CheckAttachmentFilePath(attachment, vdtmEl.GetString()!, "$.vdtm", ".vdtm", "attachment.vdtm");
        }

        if (json.TryGetProperty("height", out JsonElement heightEl) && heightEl.GetDouble() <= 0)
        {
            Error(attachment, "attachment.height", "$.height", "height must be greater than 0.");
        }

        if (json.TryGetProperty("scale", out JsonElement scaleEl) && scaleEl.GetDouble() <= 0)
        {
            Error(attachment, "attachment.scale", "$.scale", "scale must be greater than 0.");
        }

        if (json.TryGetProperty("pivot", out JsonElement pivotEl))
        {
            double u = pivotEl[0].GetDouble();
            double v = pivotEl[1].GetDouble();
            if (u < 0 || u > 1 || v < 0 || v > 1)
            {
                Error(attachment, "attachment.pivot", "$.pivot", $"pivot [{u}, {v}] components must lie between 0 and 1.");
            }
        }

        if (json.TryGetProperty("tint", out JsonElement tintEl))
        {
            CheckFxHexColor(attachment, "attachment.tint", "$.tint", tintEl.GetString()!);
        }
    }

    private void CheckAttachmentBinaryFile(Definition def, string file, string path, string ext, string magic, string rule)
    {
        if (!CheckAttachmentFilePath(def, file, path, ext, rule))
        {
            return;
        }

        ModuleSource source = _manifests[def.Module].Source;
        byte[] bytes;
        try
        {
            bytes = source.Read(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error(def, rule, path, $"Can't read '{file}': {exception.Message}");
            return;
        }

        if (!Starts(bytes, magic))
        {
            Error(def, rule, path, $"'{file}' is not a valid binary glTF (.glb) file (missing '{magic}' header).");
        }
    }

    private bool CheckAttachmentFilePath(Definition def, string file, string path, string ext, string rule)
    {
        if (!_readFiles)
        {
            return false;
        }

        ModuleSource source = _manifests[def.Module].Source;
        if (file.Split('/').Any(part => part is "" or "." or "..") || file.Contains('\\', StringComparison.Ordinal) || file.Contains(':', StringComparison.Ordinal))
        {
            Error(def, rule, path, $"'{file}' must be a relative path inside the module, with forward slashes.");
            return false;
        }

        if (InSource(file))
        {
            Error(def, rule, path, SourceProblem(file));
            return false;
        }

        if (source.Excludes(file))
        {
            Error(def, rule, path, ExcludedProblem(file));
            return false;
        }

        if (!file.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
        {
            Error(def, rule, path, $"'{file}' must use the {ext} extension.");
            return false;
        }

        if (!source.Contains(file))
        {
            Error(def, rule, path, $"There is no file '{file}' in module '{def.Module}' ({source.PathOf(file)}).");
            return false;
        }

        return true;
    }
}
