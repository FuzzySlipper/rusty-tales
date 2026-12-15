using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Campaigns;

/// <summary>A resolved declarative module option together with its owning module metadata.</summary>
public sealed record ResolvedModuleOption(
    string ModuleId,
    string ModuleTitle,
    ModuleOption Option)
{
    public string QualifiedId => $"{ModuleId}:{Option.Id}";
}

/// <summary>Collects declarative player options from module manifests and the active campaign definition.</summary>
public static class ModuleOptionsReader
{
    public static IReadOnlyList<ResolvedModuleOption> Collect(ModuleSet? set, Definition? campaign)
    {
        List<ResolvedModuleOption> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);

        if (set is not null)
        {
            foreach (LoadedModule module in set.LoadOrder)
            {
                if (module.Manifest.Options is null || module.Manifest.Options.Count == 0)
                {
                    continue;
                }

                foreach (ModuleOption option in module.Manifest.Options)
                {
                    ResolvedModuleOption resolved = new(module.Manifest.Id, module.Manifest.Title, option);
                    if (seen.Add(resolved.QualifiedId))
                    {
                        result.Add(resolved);
                    }
                }
            }
        }

        if (campaign is not null
            && campaign.Json.TryGetProperty("options", out JsonElement optionsEl)
            && optionsEl.ValueKind == JsonValueKind.Array)
        {
            string title = campaign.Name;
            if (set is not null)
            {
                LoadedModule? owner = set.LoadOrder.FirstOrDefault(m => m.Manifest.Id == campaign.Module);
                if (owner is not null)
                {
                    title = owner.Manifest.Title;
                }
            }

            HashSet<string> localSeen = new(StringComparer.Ordinal);
            int idx = 0;
            foreach (JsonElement item in optionsEl.EnumerateArray())
            {
                ModuleOption? parsed = ManifestReader.ParseOption(item, $"$.options[{idx++}]", localSeen, (_, _, _) => { });
                if (parsed is null)
                {
                    continue;
                }

                ResolvedModuleOption resolved = new(campaign.Module, title, parsed);
                if (seen.Add(resolved.QualifiedId))
                {
                    result.Add(resolved);
                }
            }
        }

        return result;
    }
}
