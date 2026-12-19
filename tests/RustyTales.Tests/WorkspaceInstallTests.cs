using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Domains;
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
        Assert.Contains(PageWorkspace.Read(page)!.Value.Notes, note => note.Contains("has module errors", StringComparison.Ordinal));
        Assert.Equal(artPacked, File.GetLastWriteTimeUtc(art));

        // Fixed and moved to 0.2.0: the list names only the new container, and the old one is gone.
        File.WriteAllText(artManifest, File.ReadAllText(artManifest)
            .Replace("\"title\": 7", "\"title\": \"Art\"", StringComparison.Ordinal)
            .Replace("\"version\": \"0.1.0\"", "\"version\": \"0.2.0\"", StringComparison.Ordinal));
        using (StringWriter bumped = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["workspace", "pack", root, "--out", page], bumped, scratch.Root));
        }

        Assert.Equal(["art-0.2.0.rpak", "rules-0.1.0.rpak"], PageWorkspace.Read(page)!.Value.Containers);
        Assert.False(File.Exists(art));
    }

    [Fact]
    public void The_games_own_folder_reads_a_stamp_written_before_stamps_named_their_workspace()
    {
        using TempModules scratch = new();
        string root = Path.Combine(scratch.Root, "workspace");
        List<ModuleDiagnostic> diagnostics = [];
        Assert.NotNull(WorkspaceScaffold.Create(root, diagnostics));
        ModuleScaffold.Create(Path.Combine(root, "modules"), ModuleKind.Ruleset, "rules", "Rules", "Test fixture.", [], diagnostics);
        ModuleScaffold.Create(Path.Combine(root, "modules"), ModuleKind.Ruleset, "broken", "Broken", "Test fixture.", [], diagnostics);
        Assert.Empty(diagnostics);
        // A valid manifest that can't be built: it requires a module nobody has.
        string brokenManifest = Path.Combine(root, "modules", "broken", "module.json");
        JsonObject broken = JsonNode.Parse(File.ReadAllText(brokenManifest))!.AsObject();
        broken["requires"] = new JsonArray(new JsonObject { ["id"] = "absent", ["version"] = "^1.0.0" });
        File.WriteAllText(brokenManifest, broken.ToJsonString());
        File.WriteAllText(Path.Combine(root, Workspace.FileName), """
            { "modules": ["modules"], "authoring": { "modules": ["modules/rules", "modules/broken"], "staging": ".tales/staged", "exports": "exports" } }
            """);
        string game = WorkspacePacking.GameDirectory(root);
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, "rules-0.0.9.rpak"), "an older version");
        File.WriteAllText(Path.Combine(game, "broken-0.1.0.rpak"), "the last copy that built");
        File.WriteAllText(
            Path.Combine(game, WorkspacePacking.StampFile),
            $"{Path.Combine(root, "modules", "rules")}\trules-0.0.9.rpak\told\n"
            + $"{Path.Combine(root, "modules", "broken")}\tbroken-0.1.0.rpak\told\n");

        List<string> problems = [];
        WorkspacePacking.Prepare(
            Workspace.Read(root, diagnostics)!,
            new NoContainers(),
            TalesDomains.Default,
            (staged, target) => File.WriteAllText(target, staged),
            "test",
            problems);

        // The good module moves to its new version and the old one goes; the broken one keeps its
        // last container, which the next stamp records under the workspace's name.
        Assert.Contains(problems, problem => problem.Contains("absent", StringComparison.Ordinal));
        Assert.Equal(["broken-0.1.0.rpak", "rules-0.1.0.rpak"], InstalledModules.In(game, []).Select(path => Path.GetFileName(path)).Order());
        Assert.Equal("the last copy that built", File.ReadAllText(Path.Combine(game, "broken-0.1.0.rpak")));
        Assert.Equal(["broken-0.1.0.rpak", "rules-0.1.0.rpak"], WorkspacePacking.Packed(game, root));
    }

    private sealed class NoContainers : IModuleContainerOpener
    {
        public OpenedModuleContainer Open(string path) => throw new IOException($"{path}: no containers in this test.");
    }

    [Fact]
    public void Pack_for_a_page_refuses_a_folder_holding_containers_it_did_not_pack_and_leaves_them_alone()
    {
        using TempModules scratch = new();
        string root = Path.Combine(scratch.Root, "workspace");
        List<ModuleDiagnostic> diagnostics = [];
        Assert.NotNull(WorkspaceScaffold.Create(root, diagnostics));
        ModuleScaffold.Create(Path.Combine(root, "modules"), ModuleKind.Ruleset, "rules", "Rules", "Test fixture.", [], diagnostics);
        Assert.Empty(diagnostics);
        File.WriteAllText(Path.Combine(root, Workspace.FileName), """
            { "modules": ["modules"], "authoring": { "modules": ["modules/rules"], "staging": ".tales/staged", "exports": "exports" } }
            """);
        string pageRoot = Path.Combine(scratch.Root, "page");
        Directory.CreateDirectory(pageRoot);
        string product = Path.Combine(pageRoot, "product.rpak");
        File.WriteAllText(product, "the page's own product");

        using StringWriter output = new();
        int code = TalesCli.Run(["workspace", "pack", root, "--out", pageRoot], output, scratch.Root);

        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("workspace.pack.foreign", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("product.rpak", output.ToString(), StringComparison.Ordinal);
        Assert.Equal("the page's own product", File.ReadAllText(product));
        Assert.False(File.Exists(Path.Combine(pageRoot, "rules-0.1.0.rpak")));

        // A folder of its own beside it packs, and packing again leaves the product alone.
        string own = Path.Combine(pageRoot, "workspace");
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["workspace", "pack", root, "--out", own], new StringWriter(), scratch.Root));
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["workspace", "pack", root, "--out", own], new StringWriter(), scratch.Root));
        Assert.True(File.Exists(Path.Combine(own, "rules-0.1.0.rpak")));
        Assert.Equal("the page's own product", File.ReadAllText(product));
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
