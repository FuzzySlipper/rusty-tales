using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Game;

namespace RustyTales.Tests;

/// <summary>The Game plays a workspace's modules from source in place of installed copies, and sees edits on Refresh.</summary>
public sealed class WorkspaceModulesTests
{
    [Fact]
    public void AWorkspaceCampaignReplacesItsInstalledCopyAndRefreshShowsEdits()
    {
        using TempModules scratch = new();
        string repository = Path.Combine(Rules.RepositoryRoot, "modules");
        List<string> installed = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(repository, id), scratch))
            .ToList();

        // A workspace authoring its own copy of the sample campaign.
        string workspace = Path.Combine(scratch.Root, "workspace");
        string campaign = Path.Combine(workspace, "modules", "sample-crypt");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), campaign);
        File.WriteAllText(Path.Combine(workspace, "tales.json"), $$"""
            {
              "modules": [{{System.Text.Json.JsonSerializer.Serialize(repository)}}],
              "authoring": { "modules": ["modules/sample-crypt"], "staging": ".tales/staged", "exports": "exports" }
            }
            """);
        Retitle(campaign, "The Edited Crypt");

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            WorkspaceModules workspaces = new([workspace]);
            ModuleLibrary library = new(
                problems =>
                {
                    List<ProductContentBundle> modules = installed.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList();
                    workspaces.Open(engine.Content, modules, problems);
                    return modules;
                },
                problems => workspaces.Prepare(engine.Content, problems));

            List<string> problems = [];
            CampaignChoice edited = Assert.Single(library.Campaigns(problems));
            Assert.Empty(problems);
            Assert.Equal("The Edited Crypt", edited.Title);
            Assert.True(library.Load(edited.Bundle, []).IsValid);

            // Refresh without an edit keeps the packed container; an edit repacks it.
            string packed = Path.Combine(workspace, ".tales", "game", "sample-crypt-0.1.0.rpak");
            DateTime written = File.GetLastWriteTimeUtc(packed);
            Assert.Equal("The Edited Crypt", Assert.Single(library.Campaigns(problems)).Title);
            Assert.Equal(written, File.GetLastWriteTimeUtc(packed));

            Retitle(campaign, "The Edited Crypt, Again");
            Assert.Equal("The Edited Crypt, Again", Assert.Single(library.Campaigns(problems)).Title);
            Assert.Empty(problems);
        });
    }

    [Fact]
    public void MultiCampaignWorkspaceSkipsUnchangedModulesAndIsolatesValidationFailures()
    {
        using TempModules scratch = new();
        string repository = Path.Combine(Rules.RepositoryRoot, "modules");
        List<string> installed = new[] { "classic", "placeholder-art" }
            .Select(id => EngineContentTests.Pack(Path.Combine(repository, id), scratch))
            .ToList();

        string workspace = Path.Combine(scratch.Root, "workspace");
        string campA = Path.Combine(workspace, "modules", "camp-a");
        string campB = Path.Combine(workspace, "modules", "camp-b");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), campA);
        CopyDirectory(Path.Combine(repository, "sample-crypt"), campB);
        ReIdAndTitle(campA, "camp-a", "Campaign Alpha");
        ReIdAndTitle(campB, "camp-b", "Campaign Beta");
        File.WriteAllText(Path.Combine(workspace, "tales.json"), $$"""
            {
              "modules": [{{System.Text.Json.JsonSerializer.Serialize(repository)}}],
              "authoring": {
                "modules": ["modules/camp-a", "modules/camp-b"],
                "staging": ".tales/staged",
                "exports": "exports"
              }
            }
            """);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            WorkspaceModules workspaces = new([workspace]);
            ModuleLibrary library = new(
                problems =>
                {
                    List<ProductContentBundle> modules = installed.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList();
                    workspaces.Open(engine.Content, modules, problems);
                    return modules;
                },
                problems => workspaces.Prepare(engine.Content, problems));

            List<string> problems = [];
            IReadOnlyList<CampaignChoice> first = library.Campaigns(problems);
            Assert.Empty(problems);
            Assert.Equal(2, first.Count);

            string packA = Path.Combine(workspace, ".tales", "game", "camp-a-0.1.0.rpak");
            string packB = Path.Combine(workspace, ".tales", "game", "camp-b-0.1.0.rpak");
            string stagedBManifest = Path.Combine(workspace, ".tales", "staged", "camp-b", "module.json");
            DateTime packBTime = File.GetLastWriteTimeUtc(packB);
            DateTime stagedBTime = File.GetLastWriteTimeUtc(stagedBManifest);

            // Edit only camp-a: camp-a repacks, camp-b's staged dir and .rpak are untouched.
            Retitle(campA, "Campaign Alpha v2");
            problems.Clear();
            IReadOnlyList<CampaignChoice> second = library.Campaigns(problems);
            Assert.Empty(problems);
            Assert.Contains(second, c => c.Title == "Campaign Alpha v2");
            Assert.Contains(second, c => c.Title == "Campaign Beta");
            Assert.Equal(packBTime, File.GetLastWriteTimeUtc(packB));
            Assert.Equal(stagedBTime, File.GetLastWriteTimeUtc(stagedBManifest));

            // Break camp-b while editing camp-a: camp-a still updates, camp-b reports a diagnostic and keeps its last-known-good .rpak.
            Retitle(campA, "Campaign Alpha v3");
            File.WriteAllText(Path.Combine(campB, "campaign.json"), "{ invalid json");
            problems.Clear();
            IReadOnlyList<CampaignChoice> third = library.Campaigns(problems);
            Assert.NotEmpty(problems);
            Assert.Contains(third, c => c.Title == "Campaign Alpha v3");
            Assert.True(File.Exists(packB));
        });
    }

    [Fact]
    public void AWorkspaceCampaignPlaysAgainstPackedModulesInItsModuleFolders()
    {
        // An outside author's workspace (rusty-goldbox #11939): its campaign requires a released
        // ruleset, art and behavior extension it has only as .rpak files in deps/, none installed.
        using TempModules scratch = new();
        string fixture = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "release-0.1.0-fuse");
        string workspace = Path.Combine(scratch.Root, "mines");
        CopyDirectory(Path.Combine(fixture, "source", "mines"), Path.Combine(workspace, "modules", "mines"));
        Directory.CreateDirectory(Path.Combine(workspace, "deps"));
        foreach (string id in new[] { "powder-rules", "powder-art", "powder-fuse" })
        {
            File.Copy(Path.Combine(fixture, "modules", $"{id}-0.1.0.rpak"), Path.Combine(workspace, "deps", $"{id}-0.1.0.rpak"));
        }

        File.WriteAllText(Path.Combine(workspace, "tales.json"), """
            {
              "modules": ["modules", "deps"],
              "authoring": { "modules": ["modules/mines"], "staging": ".tales/staged", "exports": "exports" }
            }
            """);

        // As the author does before `tales workspace launch`: compiles the campaign's scripts.
        (int built, string buildOutput) = CampaignTests.Run(scratch, "workspace", "build", workspace);
        Assert.True(built == 0, buildOutput);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            WorkspaceModules workspaces = new([workspace]);
            ModuleLibrary library = new(
                problems =>
                {
                    List<ProductContentBundle> modules = [];
                    workspaces.Open(engine.Content, modules, problems);
                    return modules;
                },
                problems => workspaces.Prepare(engine.Content, problems));

            List<string> problems = [];
            IReadOnlyList<CampaignChoice> campaigns = library.Campaigns(problems);
            Assert.True(problems.Count == 0, string.Join("\n", problems));
            CampaignChoice minefield = Assert.Single(campaigns);
            Assert.Equal("Minefield", minefield.Title);
            Assert.True(library.Load(minefield.Bundle, problems).IsValid, string.Join("\n", problems));
        });
    }

    private static void ReIdAndTitle(string module, string id, string title)
    {
        string manifest = Path.Combine(module, "module.json");
        JsonNode node = JsonNode.Parse(File.ReadAllText(manifest))!;
        node["id"] = id;
        node["title"] = title;
        File.WriteAllText(manifest, node.ToJsonString());
    }

    private static void Retitle(string module, string title)
    {
        string manifest = Path.Combine(module, "module.json");
        JsonNode node = JsonNode.Parse(File.ReadAllText(manifest))!;
        node["title"] = title;
        File.WriteAllText(manifest, node.ToJsonString());
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
