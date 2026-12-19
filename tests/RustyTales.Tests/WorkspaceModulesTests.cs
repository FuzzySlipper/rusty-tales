using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Game;
using RustyTales.Core.Modules;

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

    [Fact]
    public void AWorkspaceDependencyKeepsOtherInstalledVersionsOfItsModule()
    {
        // #11939 review: the workspace's deps/ holds classic 0.1.0 while the library holds classic 0.2.0
        // and a campaign that needs it; both campaigns load with the workspace mounted.
        using TempModules scratch = new();
        string repository = Path.Combine(Rules.RepositoryRoot, "modules");
        string newer = Path.Combine(scratch.Root, "src", "classic");
        CopyDirectory(Path.Combine(repository, "classic"), newer);
        SetVersion(newer, "0.2.0");
        string later = Path.Combine(scratch.Root, "src", "later-crypt");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), later);
        ReIdAndTitle(later, "later-crypt", "The Later Crypt");
        JsonNode laterManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(later, "module.json")))!;
        laterManifest["requires"]![0]!["version"] = "^0.2.0";
        File.WriteAllText(Path.Combine(later, "module.json"), laterManifest.ToJsonString());
        Directory.CreateDirectory(Path.Combine(scratch.Root, "library"));
        Directory.CreateDirectory(Path.Combine(scratch.Root, "art"));

        // The art is both installed and in a workspace module folder: the same version, opened once.
        List<string> installed =
        [
            EngineContentTests.Pack(newer, scratch, Path.Combine(scratch.Root, "library", "classic-0.2.0.rpak")),
            EngineContentTests.Pack(Path.Combine(repository, "placeholder-art"), scratch, Path.Combine(scratch.Root, "art", "placeholder-art-0.1.0.rpak")),
            PackWith(later, scratch, Path.Combine(scratch.Root, "library", "later-crypt-0.1.0.rpak"), Path.Combine(scratch.Root, "src"), repository),
        ];

        string workspace = Path.Combine(scratch.Root, "workspace");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), Path.Combine(workspace, "modules", "sample-crypt"));
        Directory.CreateDirectory(Path.Combine(workspace, "deps"));
        EngineContentTests.Pack(Path.Combine(repository, "classic"), scratch, Path.Combine(workspace, "deps", "classic-0.1.0.rpak"));
        File.WriteAllText(Path.Combine(workspace, "tales.json"), """
            {
              "modules": ["modules", "deps", "../art"],
              "authoring": { "modules": ["modules/sample-crypt"], "staging": ".tales/staged", "exports": "exports" }
            }
            """);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            WorkspaceModules workspaces = new([workspace]);
            int opened = 0;
            ModuleLibrary library = new(
                problems =>
                {
                    List<ProductContentBundle> modules = installed.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList();
                    workspaces.Open(engine.Content, modules, problems);
                    opened = modules.Count;
                    return modules;
                },
                problems => workspaces.Prepare(engine.Content, problems));

            List<string> problems = [];
            IReadOnlyList<CampaignChoice> campaigns = library.Campaigns(problems);
            Assert.Equal(5, opened); // classic 0.2.0, later-crypt, placeholder-art once, classic 0.1.0, sample-crypt
            Assert.True(problems.Count == 0, string.Join("\n", problems));
            foreach ((string title, string classic) in new[] { ("The Sample Crypt", "0.1.0"), ("The Later Crypt", "0.2.0") })
            {
                CampaignChoice choice = Assert.Single(campaigns, campaign => campaign.Title == title);
                ModuleSet set = library.Load(choice.Bundle, []);
                Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(diagnostic => diagnostic.Message)));
                Assert.Equal(classic, set.LoadOrder.Single(module => module.Manifest.Id == "classic").Manifest.Version.ToString());
            }
        });
    }

    [Fact]
    public void AWebExportCopiesThePageAndListsTheModulesThePageDoesNotCarry()
    {
        // #11922: sample-crypt is authored, classic 0.1.1 is a packed dependency in deps/, and
        // placeholder-art is built into the page, so the export carries only the first two.
        using TempModules scratch = new();
        string repository = Path.Combine(Rules.RepositoryRoot, "modules");
        string workspace = Path.Combine(scratch.Root, "workspace");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), Path.Combine(workspace, "modules", "sample-crypt"));
        string classic = Path.Combine(scratch.Root, "src", "classic");
        CopyDirectory(Path.Combine(repository, "classic"), classic);
        SetVersion(classic, "0.1.1");
        Directory.CreateDirectory(Path.Combine(workspace, "deps"));
        EngineContentTests.Pack(classic, scratch, Path.Combine(workspace, "deps", "classic-0.1.1.rpak"));
        File.WriteAllText(Path.Combine(workspace, "tales.json"), new JsonObject
        {
            ["modules"] = new JsonArray("modules", "deps", repository),
            ["authoring"] = new JsonObject { ["modules"] = new JsonArray("modules/sample-crypt"), ["staging"] = ".tales/staged", ["exports"] = "exports" },
        }.ToJsonString());

        // A stand-in for `rusty build --web`'s folder: its bootstrap, a file, and the product's built-in modules.
        string page = Path.Combine(scratch.Root, "page");
        scratch.Write("page/index.html", "<!doctype html>");
        scratch.Write("page/_framework/dotnet.native.a.wasm", "wasm");
        scratch.Write("page/product-bootstrap.json", """{ "engine": { "pair": "test" }, "liveDebug": false, "product": { "id": "rusty-tales", "title": "Rusty Tales" } }""");
        foreach (string builtIn in new[] { "classic", "placeholder-art" })
        {
            scratch.Write($"product/content/{builtIn}/module.json", File.ReadAllText(Path.Combine(repository, builtIn, "module.json")));
        }

        Assert.Null(ContentPacker.Pack(Path.Combine(scratch.Root, "product"), Path.Combine(page, "product.rpak")));
        string site = Path.Combine(scratch.Root, "site");
        (int code, string printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page, "--json");
        Assert.True(code == 0, printed);
        using (JsonDocument json = JsonDocument.Parse(printed))
        {
            JsonElement web = json.RootElement.GetProperty("web");
            Assert.Equal(["sample-crypt-0.1.0.rpak", "classic-0.1.1.rpak"], web.GetProperty("containers").EnumerateArray().Select(item => item.GetString()));
            Assert.Equal("sample-crypt", web.GetProperty("start").GetString());
        }

        Assert.Equal("<!doctype html>", File.ReadAllText(Path.Combine(site, "index.html")));
        Assert.True(File.Exists(Path.Combine(site, "_framework", "dotnet.native.a.wasm")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(workspace, "deps", "classic-0.1.1.rpak")), File.ReadAllBytes(Path.Combine(site, "modules", "classic-0.1.1.rpak")));
        Assert.False(File.Exists(Path.Combine(site, "modules", "placeholder-art-0.1.0.rpak")));
        JsonNode bootstrap = JsonNode.Parse(File.ReadAllText(Path.Combine(site, "product-bootstrap.json")))!;
        Assert.Equal(
            ["modules/sample-crypt-0.1.0.rpak", "modules/classic-0.1.1.rpak", "modules/workspace.json"],
            bootstrap["containers"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.False(bootstrap["liveDebug"]!.GetValue<bool>());
        Assert.Equal("sample-crypt", PageWorkspace.Read(Path.Combine(site, "modules"))!.Value.Start);

        // A rebuilt page names its files anew: exporting again removes the earlier export's files and keeps the author's own.
        File.Move(Path.Combine(page, "_framework", "dotnet.native.a.wasm"), Path.Combine(page, "_framework", "dotnet.native.b.wasm"));
        scratch.Write("site/CNAME", "tales.example");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.True(code == 0, printed);
        Assert.False(File.Exists(Path.Combine(site, "_framework", "dotnet.native.a.wasm")));
        Assert.True(File.Exists(Path.Combine(site, "_framework", "dotnet.native.b.wasm")));
        Assert.Equal("tales.example", File.ReadAllText(Path.Combine(site, "CNAME")));

        // A playtest page would run debug commands for any script on it, and a folder of other files isn't the export's to clear.
        scratch.Write("page/product-bootstrap.json", """{ "liveDebug": true, "product": { "id": "rusty-tales" } }""");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("--live-debug", printed, StringComparison.Ordinal);
        scratch.Write("page/product-bootstrap.json", """{ "liveDebug": false, "product": { "id": "rusty-tales" } }""");
        scratch.Write("other/notes.txt", "mine");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", Path.Combine(scratch.Root, "other"), "--page", page);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("didn't write there", printed, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(scratch.Root, "other", "notes.txt")));
    }

    private static string PackWith(string directory, TempModules scratch, string output, params string[] modules)
    {
        (int code, string printed) = CampaignTests.Run(scratch, ["module", "pack", directory, "--output", output, .. modules.SelectMany(dir => new[] { "--modules", dir })]);
        Assert.True(code == 0, printed);
        return output;
    }

    private static void SetVersion(string module, string version)
    {
        string manifest = Path.Combine(module, "module.json");
        JsonNode node = JsonNode.Parse(File.ReadAllText(manifest))!;
        node["version"] = version;
        File.WriteAllText(manifest, node.ToJsonString());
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
