using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Tests;

/// <summary>Tests that point the module library somewhere else through its environment variable.</summary>
[CollectionDefinition(nameof(ModuleLibraryVariable), DisableParallelization = true)]
public sealed class ModuleLibraryVariable;

[Collection(nameof(ModuleLibraryVariable))]
public sealed class WorkspaceInstallTests
{
    [Fact]
    public void Pack_for_a_page_repacks_only_what_changed_and_keeps_the_last_good_copy_of_a_broken_module()
    {
        using TempModules scratch = new();
        string root = Path.Combine(scratch.Root, "workspace");
        List<ModuleDiagnostic> diagnostics = [];
        Assert.NotNull(WorkspaceScaffold.Create(root, diagnostics));
        string modules = Path.Combine(root, "modules");
        ModuleScaffold.Create(modules, ModuleKind.Ruleset, "rules", "Rules", "Test fixture.", [], diagnostics);
        ModuleScaffold.Create(modules, ModuleKind.Assets, "art", "Art", "Test fixture.", [], diagnostics);
        Assert.Empty(diagnostics);
        File.WriteAllText(Path.Combine(root, Workspace.FileName), """
            {
              "modules": ["modules"],
              "authoring": { "modules": ["modules/rules", "modules/art"], "staging": ".tales/staged", "exports": "exports" }
            }
            """);
        string page = Path.Combine(scratch.Root, "page", "workspace");

        using (StringWriter first = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["workspace", "pack", root, "--out", page, "--json"], first, scratch.Root));
            using JsonDocument json = JsonDocument.Parse(first.ToString());
            Assert.Equal(["art-0.1.0.rpak", "rules-0.1.0.rpak"], json.RootElement.GetProperty("containers").EnumerateArray().Select(item => item.GetString()));
        }

        string rules = Path.Combine(page, "rules-0.1.0.rpak");
        string art = Path.Combine(page, "art-0.1.0.rpak");
        DateTime rulesPacked = File.GetLastWriteTimeUtc(rules);
        DateTime artPacked = File.GetLastWriteTimeUtc(art);
        byte[] goodArt = File.ReadAllBytes(art);
        Assert.Equal(["art-0.1.0.rpak", "rules-0.1.0.rpak"], JsonDocument.Parse(File.ReadAllText(Path.Combine(page, PageWorkspace.FileName))).RootElement.GetProperty("modules").EnumerateArray().Select(item => item.GetString()));

        // A broken art module keeps its last good container, and the note says why, as the desktop Game's would.
        string artManifest = Path.Combine(modules, "art", "module.json");
        File.WriteAllText(artManifest, File.ReadAllText(artManifest).Replace("\"title\": \"Art\"", "\"title\": 7", StringComparison.Ordinal));
        using (StringWriter broken = new())
        {
            Assert.Equal(TalesCli.Invalid, TalesCli.Run(["workspace", "pack", root, "--out", page], broken, scratch.Root));
            Assert.Contains("has module errors", broken.ToString(), StringComparison.Ordinal);
        }

        Assert.Equal(goodArt, File.ReadAllBytes(art));
        Assert.Equal(rulesPacked, File.GetLastWriteTimeUtc(rules));
        Assert.Contains(PageWorkspace.Notes(page), note => note.Contains("has module errors", StringComparison.Ordinal));
        Assert.Equal(artPacked, File.GetLastWriteTimeUtc(art));
    }

    [Fact]
    public void InstallPacksEveryAuthoredModuleIntoTheLibraryAndLeavesExportsAlone()
    {
        using TempModules scratch = new();
        string root = Path.Combine(scratch.Root, "workspace");
        List<ModuleDiagnostic> diagnostics = [];
        Assert.NotNull(WorkspaceScaffold.Create(root, diagnostics));
        string modules = Path.Combine(root, "modules");
        Directory.CreateDirectory(modules);
        ModuleScaffold.Create(modules, ModuleKind.Ruleset, "rules", "Rules", "Test fixture.", [], diagnostics);
        ModuleScaffold.Create(modules, ModuleKind.Assets, "art", "Art", "Test fixture.", [], diagnostics);
        Assert.Empty(diagnostics);
        File.WriteAllText(Path.Combine(root, Workspace.FileName), """
            {
              "modules": ["modules"],
              "authoring": { "modules": ["modules/rules", "modules/art"], "staging": ".tales/staged", "exports": "exports" }
            }
            """);
        string library = Path.Combine(scratch.Root, "library");

        string? previous = Environment.GetEnvironmentVariable(InstalledModules.DirectoryVariable);
        Environment.SetEnvironmentVariable(InstalledModules.DirectoryVariable, library);
        try
        {
            using StringWriter output = new();
            int code = TalesCli.Run(["workspace", "install", root, "--json"], output, scratch.Root);

            Assert.Equal(TalesCli.Ok, code);
            using JsonDocument json = JsonDocument.Parse(output.ToString());
            Assert.Equal(2, json.RootElement.GetProperty("exports").GetArrayLength());
            Assert.True(File.Exists(Path.Combine(library, "rules-0.1.0.rpak")));
            Assert.True(File.Exists(Path.Combine(library, "art-0.1.0.rpak")));
            string exports = Path.Combine(root, "exports");
            Assert.False(Directory.Exists(exports) && Directory.EnumerateFiles(exports, "*.rpak").Any());
        }
        finally
        {
            Environment.SetEnvironmentVariable(InstalledModules.DirectoryVariable, previous);
        }
    }
}
