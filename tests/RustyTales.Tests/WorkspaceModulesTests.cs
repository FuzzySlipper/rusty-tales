using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Game;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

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
        // placeholder-art is built into the page as it is in the repository, so the export carries only the first two.
        using TempModules scratch = new();
        string repository = Path.Combine(Rules.RepositoryRoot, "modules");
        string workspace = Path.Combine(scratch.Root, "workspace");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), Path.Combine(workspace, "modules", "sample-crypt"));
        string classic = Path.Combine(scratch.Root, "src", "classic");
        CopyDirectory(Path.Combine(repository, "classic"), classic);
        SetVersion(classic, "0.1.1");
        Directory.CreateDirectory(Path.Combine(workspace, "deps"));
        EngineContentTests.Pack(classic, scratch, Path.Combine(workspace, "deps", "classic-0.1.1.rpak"));
        WriteWorkspace(workspace, ["modules/sample-crypt"], "modules", "deps", repository);

        // A stand-in for `rusty build --web`'s folder: its bootstrap, a file, and the product's built-in modules.
        string page = Path.Combine(scratch.Root, "page");
        scratch.Write("page/index.html", "<!doctype html>");
        scratch.Write("page/_framework/dotnet.native.a.wasm", "wasm");
        WritePage(scratch, TalesVersion.EngineVersion);
        string product = Path.Combine(scratch.Root, "product");
        CopyKept(Path.Combine(repository, "classic"), Path.Combine(product, "content", "classic"));
        CopyKept(Path.Combine(repository, "placeholder-art"), Path.Combine(product, "content", "placeholder-art"));
        Assert.Null(ContentPacker.Pack(product, Path.Combine(page, "product.rpak")));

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
        PageWorkspaceList list = PageWorkspace.Read(Path.Combine(site, "modules"))!;
        Assert.Equal("sample-crypt", list.Start);
        Assert.Equal(["sample-crypt-0.1.0.rpak"], list.Containers);
        Assert.Equal(["classic-0.1.1.rpak"], list.Required);

        // A rebuilt page names its files anew: exporting again removes the earlier export's files and keeps the author's own.
        File.Move(Path.Combine(page, "_framework", "dotnet.native.a.wasm"), Path.Combine(page, "_framework", "dotnet.native.b.wasm"));
        scratch.Write("site/CNAME", "tales.example");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.True(code == 0, printed);
        Assert.False(File.Exists(Path.Combine(site, "_framework", "dotnet.native.a.wasm")));
        Assert.True(File.Exists(Path.Combine(site, "_framework", "dotnet.native.b.wasm")));
        Assert.Equal("tales.example", File.ReadAllText(Path.Combine(site, "CNAME")));

        // A page that has a file of the author's own name would write over it: refused, with the earlier export left in place.
        scratch.Write("page/CNAME", "other.example");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("holds CNAME, which the earlier export didn't write", printed, StringComparison.Ordinal);
        Assert.Equal("tales.example", File.ReadAllText(Path.Combine(site, "CNAME")));
        Assert.True(File.Exists(Path.Combine(site, "_framework", "dotnet.native.b.wasm")));
        File.Delete(Path.Combine(page, "CNAME"));

        // Nor may a page file land on the author's folder, or a page folder on the author's file: refused before anything is cleared.
        scratch.Write("site/downloads/mine.txt", "mine");
        scratch.Write("page/downloads", "page");
        scratch.Write("site/assets", "mine");
        scratch.Write("page/assets/a.js", "page");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("holds downloads/mine.txt, assets", printed, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(site, WebExport.ListFile)));
        Assert.True(File.Exists(Path.Combine(site, "_framework", "dotnet.native.b.wasm")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(site, "downloads", "mine.txt")));
        Directory.Delete(Path.Combine(site, "downloads"), recursive: true);
        File.Delete(Path.Combine(site, "assets"));

        // Where the earlier page had a folder and the new one a file of that name (or the other way about), the export replaces it.
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.True(code == 0, printed);
        File.Delete(Path.Combine(page, "downloads"));
        scratch.Write("page/downloads/readme.txt", "page");
        Directory.Delete(Path.Combine(page, "assets"), recursive: true);
        scratch.Write("page/assets", "page");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.True(code == 0, printed);
        Assert.Equal("page", File.ReadAllText(Path.Combine(site, "downloads", "readme.txt")));
        Assert.Equal("page", File.ReadAllText(Path.Combine(site, "assets")));
        Directory.Delete(Path.Combine(page, "downloads"), recursive: true);
        File.Delete(Path.Combine(page, "assets"));

        // A copy that fails part way (here a page file it can't read; a full disk alike) leaves the list of what the
        // export may have written, so once the cause is fixed the export runs again in the same folder.
        if (!OperatingSystem.IsWindows())
        {
            scratch.Write("page/zz-unreadable.bin", "page");
            string unreadable = Path.Combine(page, "zz-unreadable.bin");
            File.SetUnixFileMode(unreadable, UnixFileMode.None);
            try
            {
                (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
                Assert.Equal(TalesCli.Invalid, code);
                Assert.Contains("Can't write the browser export", printed, StringComparison.Ordinal);
                Assert.Contains("zz-unreadable.bin", File.ReadAllText(Path.Combine(site, WebExport.ListFile)), StringComparison.Ordinal);
            }
            finally
            {
                File.SetUnixFileMode(unreadable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
            Assert.True(code == 0, printed);
            File.Delete(unreadable);
            (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
            Assert.True(code == 0, printed);
            Assert.False(File.Exists(Path.Combine(site, "zz-unreadable.bin")));
        }

        // The list is written to a file of its own beside it and moved over it: a file of the author's with a name
        // like it keeps its bytes, and no file is left behind.
        scratch.Write("site/tales-web-export.json.next", "my draft");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.True(code == 0, printed);
        Assert.Equal("my draft", File.ReadAllText(Path.Combine(site, "tales-web-export.json.next")));
        Assert.Equal(["tales-web-export.json.next"], Directory.EnumerateFiles(site).Select(Path.GetFileName).Where(name => name!.EndsWith(".next", StringComparison.Ordinal)));
        File.Delete(Path.Combine(site, "tales-web-export.json.next"));

        // An empty site it can't write to is a problem it reports, not a crash.
        if (!OperatingSystem.IsWindows())
        {
            string locked = Path.Combine(scratch.Root, "locked");
            Directory.CreateDirectory(locked);
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", locked, "--page", page, "--json");
                Assert.Equal(TalesCli.Invalid, code);
                using JsonDocument refused = JsonDocument.Parse(printed);
                Assert.Contains(refused.RootElement.GetProperty("diagnostics").EnumerateArray(), item => item.GetProperty("message").GetString()!.StartsWith("Can't write the browser export", StringComparison.Ordinal));
            }
            finally
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // Nor does a list that can't be written (here the site is read-only; a full disk alike) cost the last one.
        if (!OperatingSystem.IsWindows())
        {
            string listed = File.ReadAllText(Path.Combine(site, WebExport.ListFile));
            UnixFileMode mode = File.GetUnixFileMode(site);
            File.SetUnixFileMode(site, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
                Assert.Equal(TalesCli.Invalid, code);
                Assert.Equal(listed, File.ReadAllText(Path.Combine(site, WebExport.ListFile)));
            }
            finally
            {
                File.SetUnixFileMode(site, mode);
            }

            (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
            Assert.True(code == 0, printed);
        }

        // A site in the exports or staging folder would go with the next build's clean-up: refused before anything is written.
        scratch.Write("workspace/exports/site/CNAME", "tales.example");
        foreach (string inside in new[] { "exports/site", ".tales/staged/site" })
        {
            (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", Path.Combine(workspace, inside), "--page", page);
            Assert.Equal(TalesCli.Invalid, code);
            Assert.Contains("which every build empties", printed, StringComparison.Ordinal);
        }

        Assert.Equal("tales.example", File.ReadAllText(Path.Combine(workspace, "exports", "site", "CNAME")));

        // So would a page there, even with the site outside: refused, and the page is still there.
        foreach (string inside in new[] { "exports/prebuilt", ".tales/staged/prebuilt" })
        {
            string copied = Path.Combine(workspace, inside);
            CopyDirectory(page, copied);
            (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", Path.Combine(scratch.Root, "elsewhere"), "--page", copied);
            Assert.Equal(TalesCli.Invalid, code);
            Assert.Contains("--page", printed, StringComparison.Ordinal);
            Assert.Contains("so the page would be deleted", printed, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(copied, "product.rpak")));
            Directory.Delete(copied, recursive: true);
        }

        Assert.False(Directory.Exists(Path.Combine(scratch.Root, "elsewhere")));

        // A site inside the page would copy its own output, and one holding the page would clear and write over it.
        foreach ((string nested, string where) in new[] { (Path.Combine(page, "site"), "is inside"), (scratch.Root, "holds") })
        {
            (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", nested, "--page", page);
            Assert.Equal(TalesCli.Invalid, code);
            Assert.Contains($"{where} the page it copies", printed, StringComparison.Ordinal);
        }

        Assert.False(Directory.Exists(Path.Combine(page, "site")));

        // A page from another Tales neither installs the site's containers nor opens its campaign.
        WritePage(scratch, "0.1.0-dev.9e661c4d5a47");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("0.1.0-dev.9e661c4d5a47", printed, StringComparison.Ordinal);
        Assert.Contains("rebuild the page", printed, StringComparison.Ordinal);

        // A playtest page would run debug commands for any script on it, and a folder of other files isn't the export's to clear.
        WritePage(scratch, TalesVersion.EngineVersion, liveDebug: true);
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("--live-debug", printed, StringComparison.Ordinal);
        WritePage(scratch, TalesVersion.EngineVersion);
        scratch.Write("other/notes.txt", "mine");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", Path.Combine(scratch.Root, "other"), "--page", page);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("didn't write there", printed, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(scratch.Root, "other", "notes.txt")));
    }

    [Fact]
    public void AWebExportCarriesADependencyWhoseFilesDifferFromThePagesCopyOfThatVersion()
    {
        // #11922: placeholder-art 0.1.0 with a changed backdrop is the same version as the page's but not its files.
        using TempModules scratch = new();
        string repository = Path.Combine(Rules.RepositoryRoot, "modules");
        string workspace = Path.Combine(scratch.Root, "workspace");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), Path.Combine(workspace, "modules", "sample-crypt"));
        string art = Path.Combine(scratch.Root, "src", "placeholder-art");
        CopyKept(Path.Combine(repository, "placeholder-art"), art);
        string picture = Directory.EnumerateFiles(art, "*.png", SearchOption.AllDirectories).Order(StringComparer.Ordinal).First();
        File.AppendAllText(picture, "repainted");
        Directory.CreateDirectory(Path.Combine(workspace, "deps"));
        EngineContentTests.Pack(Path.Combine(repository, "classic"), scratch, Path.Combine(workspace, "deps", "classic-0.1.0.rpak"));
        EngineContentTests.Pack(art, scratch, Path.Combine(workspace, "deps", "placeholder-art-0.1.0.rpak"));
        WriteWorkspace(workspace, ["modules/sample-crypt"], "modules", "deps");

        string page = Path.Combine(scratch.Root, "page");
        WritePage(scratch, TalesVersion.EngineVersion);
        string product = Path.Combine(scratch.Root, "product");
        CopyKept(Path.Combine(repository, "classic"), Path.Combine(product, "content", "classic"));
        CopyKept(Path.Combine(repository, "placeholder-art"), Path.Combine(product, "content", "placeholder-art"));
        Assert.Null(ContentPacker.Pack(product, Path.Combine(page, "product.rpak")));

        // The packed copy that differs goes into the site; classic, the page's own files, doesn't.
        string site = Path.Combine(scratch.Root, "site");
        (int code, string printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.True(code == 0, printed);
        Assert.Equal(["placeholder-art-0.1.0.rpak"], PageWorkspace.Read(Path.Combine(site, "modules"))!.Required);

        // A loose copy that differs can't go into a site: the export says how to pack it.
        File.Delete(Path.Combine(workspace, "deps", "placeholder-art-0.1.0.rpak"));
        WriteWorkspace(workspace, ["modules/sample-crypt"], "modules", "deps", Path.Combine(scratch.Root, "src"));
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("its files differ from the copy of that version the page carries built in", printed, StringComparison.Ordinal);
        Assert.Contains("tales module pack", printed, StringComparison.Ordinal);
    }

    [Fact]
    public void APackedPageCarriesTheWorkspacesPackedRequiresAndOpensItsCampaign()
    {
        // #11967: the v0.1.0 release's mines workspace, whose campaign's requires exist only as packed deps.
        using TempModules scratch = new();
        string fixture = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "release-0.1.0-fuse");
        string workspace = Path.Combine(scratch.Root, "workspace");
        CopyDirectory(Path.Combine(fixture, "source", "mines"), Path.Combine(workspace, "modules", "mines"));
        string deps = Path.Combine(workspace, "deps");
        Directory.CreateDirectory(deps);
        string[] powder = ["powder-art-0.1.0.rpak", "powder-fuse-0.1.0.rpak", "powder-rules-0.1.0.rpak"];
        foreach (string pack in powder)
        {
            File.Copy(Path.Combine(fixture, "modules", pack), Path.Combine(deps, pack));
        }

        WriteWorkspace(workspace, ["modules/mines"], "modules", "deps");
        string page = Path.Combine(scratch.Root, "page", "workspace");
        (int code, string printed) = CampaignTests.Run(scratch, "workspace", "pack", workspace, "--out", page);
        Assert.True(code == 0, printed);
        PageWorkspaceList list = PageWorkspace.Read(page)!;
        Assert.Equal(["mines-0.1.0.rpak"], list.Containers);
        Assert.Equal(powder, list.Required.Order(StringComparer.Ordinal));
        foreach (string pack in powder)
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(deps, pack)), File.ReadAllBytes(Path.Combine(page, pack)));
        }

        // The page opens what the list names, as it installed them, and plays Minefield.
        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                ModuleLibrary library = new(problems =>
                {
                    List<ProductContentBundle> modules = [];
                    WorkspaceModules.OpenInstalledByPage(engine.Content, page, modules, problems);
                    return modules;
                });
                List<string> problems = [];
                IReadOnlyList<CampaignChoice> campaigns = library.Campaigns(problems);
                Assert.True(problems.Count == 0, string.Join("\n", problems));
                ModuleSet set = library.Load(Assert.Single(campaigns, campaign => campaign.Title == "Minefield").Bundle, []);
                Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(diagnostic => diagnostic.Message)));
                Assert.Equal(["powder-art", "powder-fuse", "powder-rules"], set.LoadOrder.Select(module => module.Manifest.Id).Where(id => id != "mines").Order(StringComparer.Ordinal));
            });
        }

        // Packing again neither refuses the folder nor removes anything.
        (code, printed) = CampaignTests.Run(scratch, "workspace", "pack", workspace, "--out", page);
        Assert.True(code == 0, printed);
        Assert.Equal(powder, PageWorkspace.Read(page)!.Required.Order(StringComparer.Ordinal));
        Assert.All(powder.Append("mines-0.1.0.rpak"), file => Assert.True(File.Exists(Path.Combine(page, file)), file));

        // A dep the workspace drops leaves the page; a container the pack didn't put there still stops it.
        File.Delete(Path.Combine(deps, "powder-art-0.1.0.rpak"));
        (code, printed) = CampaignTests.Run(scratch, "workspace", "pack", workspace, "--out", page);
        Assert.True(code == 0, printed);
        Assert.False(File.Exists(Path.Combine(page, "powder-art-0.1.0.rpak")));
        Assert.Equal(["powder-fuse-0.1.0.rpak", "powder-rules-0.1.0.rpak"], PageWorkspace.Read(page)!.Required.Order(StringComparer.Ordinal));
        File.Copy(Path.Combine(fixture, "modules", "powder-alarm-0.1.0.rpak"), Path.Combine(page, "powder-alarm-0.1.0.rpak"));
        (code, printed) = CampaignTests.Run(scratch, "workspace", "pack", workspace, "--out", page);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("powder-alarm-0.1.0.rpak", printed, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherWorkspacesPackLeavesTheContainersOnePackCarriedAlone()
    {
        // #11967: mines packs into a shared folder while its campaign has an error (so it packs nothing
        // of its own), but still carries its deps; a second workspace packing there must not take them.
        using TempModules scratch = new();
        string fixture = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "release-0.1.0-fuse");
        string mines = Path.Combine(scratch.Root, "mines");
        CopyDirectory(Path.Combine(fixture, "source", "mines"), Path.Combine(mines, "modules", "mines"));
        Directory.CreateDirectory(Path.Combine(mines, "deps"));
        string[] powder = ["powder-art-0.1.0.rpak", "powder-fuse-0.1.0.rpak", "powder-rules-0.1.0.rpak"];
        foreach (string pack in powder)
        {
            File.Copy(Path.Combine(fixture, "modules", pack), Path.Combine(mines, "deps", pack));
        }

        WriteWorkspace(mines, ["modules/mines"], "modules", "deps");
        string campaign = Path.Combine(mines, "modules", "mines", "campaign.json");
        string good = File.ReadAllText(campaign);
        File.WriteAllText(campaign, good.Replace("\"powder-art:stone_slate\"", "\"powder-art:no_such_skin\"", StringComparison.Ordinal));
        string shared = Path.Combine(scratch.Root, "shared");
        (int code, string printed) = CampaignTests.Run(scratch, "workspace", "pack", mines, "--out", shared);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Empty(PageWorkspace.Read(shared)!.Containers);
        Assert.Equal(powder, PageWorkspace.Read(shared)!.Required.Order(StringComparer.Ordinal));

        string other = Path.Combine(scratch.Root, "other");
        CopyDirectory(Path.Combine(fixture, "source", "mines-drill"), Path.Combine(other, "modules", "mines-drill"));
        WriteWorkspace(other, ["modules/mines-drill"], "modules");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "pack", other, "--out", shared);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("didn't pack there", printed, StringComparison.Ordinal);
        Assert.All(powder, file => Assert.True(File.Exists(Path.Combine(shared, file)), file));

        // The workspace that carried them packs there again, fixed, and keeps them.
        File.WriteAllText(campaign, good);
        (code, printed) = CampaignTests.Run(scratch, "workspace", "pack", mines, "--out", shared);
        Assert.True(code == 0, printed);
        Assert.Equal(["mines-0.1.0.rpak"], PageWorkspace.Read(shared)!.Containers);
        Assert.Equal(powder, PageWorkspace.Read(shared)!.Required.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AWebExportsDependencyGoesBesideThePagesOwnVersion()
    {
        // #11922: two campaigns need classic 0.1.0 (built into the page) and 0.1.1 (carried); the page keeps both.
        using TempModules scratch = new();
        string repository = Path.Combine(Rules.RepositoryRoot, "modules");
        string workspace = Path.Combine(scratch.Root, "workspace");
        string first = Path.Combine(workspace, "modules", "sample-crypt");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), first);
        RequireClassic(first, "0.1.0");
        string second = Path.Combine(workspace, "modules", "later-crypt");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), second);
        ReIdAndTitle(second, "later-crypt", "The Later Crypt");
        RequireClassic(second, "0.1.1");
        string classic = Path.Combine(scratch.Root, "src", "classic");
        CopyDirectory(Path.Combine(repository, "classic"), classic);
        SetVersion(classic, "0.1.1");
        Directory.CreateDirectory(Path.Combine(workspace, "deps"));
        EngineContentTests.Pack(classic, scratch, Path.Combine(workspace, "deps", "classic-0.1.1.rpak"));
        WriteWorkspace(workspace, ["modules/sample-crypt", "modules/later-crypt"], "modules", "deps", repository);

        string page = Path.Combine(scratch.Root, "page");
        WritePage(scratch, TalesVersion.EngineVersion);
        string product = Path.Combine(scratch.Root, "product");
        CopyKept(Path.Combine(repository, "classic"), Path.Combine(product, "content", "classic"));
        CopyKept(Path.Combine(repository, "placeholder-art"), Path.Combine(product, "content", "placeholder-art"));
        Assert.Null(ContentPacker.Pack(product, Path.Combine(page, "product.rpak")));

        string site = Path.Combine(scratch.Root, "site");
        (int code, string printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page, "--start", "sample-crypt");
        Assert.True(code == 0, printed);
        string installed = Path.Combine(site, "modules");
        Assert.Equal(["classic-0.1.1.rpak"], PageWorkspace.Read(installed)!.Required);

        // The page's modules as the browser has them, then what the site installed.
        Directory.CreateDirectory(Path.Combine(scratch.Root, "builtin"));
        List<string> builtIn =
        [
            EngineContentTests.Pack(Path.Combine(repository, "classic"), scratch, Path.Combine(scratch.Root, "builtin", "classic-0.1.0.rpak")),
            EngineContentTests.Pack(Path.Combine(repository, "placeholder-art"), scratch, Path.Combine(scratch.Root, "builtin", "placeholder-art-0.1.0.rpak")),
        ];
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(problems =>
            {
                List<ProductContentBundle> modules = builtIn.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList();
                WorkspaceModules.OpenInstalledByPage(engine.Content, installed, modules, problems);
                return modules;
            });
            List<string> problems = [];
            IReadOnlyList<CampaignChoice> campaigns = library.Campaigns(problems);
            Assert.True(problems.Count == 0, string.Join("\n", problems));
            foreach ((string title, string version) in new[] { ("The Sample Crypt", "0.1.0"), ("The Later Crypt", "0.1.1") })
            {
                ModuleSet set = library.Load(Assert.Single(campaigns, campaign => campaign.Title == title).Bundle, []);
                Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(diagnostic => diagnostic.Message)));
                Assert.Equal(version, set.LoadOrder.Single(module => module.Manifest.Id == "classic").Manifest.Version.ToString());
            }
        });
    }

    [Fact]
    public void AWebExportRefusesACampaignTheBrowserWouldLoadWithANewerBuiltInVersion()
    {
        // #11922: sample-crypt allows classic >=0.0.9 <0.2.0 and was checked with the packed 0.0.9, but the
        // page carries 0.1.0, which the browser would pick instead: the export says so rather than writing a page that may not open.
        using TempModules scratch = new();
        string repository = Path.Combine(Rules.RepositoryRoot, "modules");
        string workspace = Path.Combine(scratch.Root, "workspace");
        string crypt = Path.Combine(workspace, "modules", "sample-crypt");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), crypt);
        RequireClassic(crypt, ">=0.0.9 <0.2.0");
        string classic = Path.Combine(scratch.Root, "src", "classic");
        CopyDirectory(Path.Combine(repository, "classic"), classic);
        SetVersion(classic, "0.0.9");
        Directory.CreateDirectory(Path.Combine(workspace, "deps"));
        EngineContentTests.Pack(classic, scratch, Path.Combine(workspace, "deps", "classic-0.0.9.rpak"));
        CopyKept(Path.Combine(repository, "placeholder-art"), Path.Combine(scratch.Root, "art", "placeholder-art"));
        WriteWorkspace(workspace, ["modules/sample-crypt"], "modules", "deps", Path.Combine(scratch.Root, "art"));

        string page = Path.Combine(scratch.Root, "page");
        WritePage(scratch, TalesVersion.EngineVersion);
        string product = Path.Combine(scratch.Root, "product");
        CopyKept(Path.Combine(repository, "classic"), Path.Combine(product, "content", "classic"));
        CopyKept(Path.Combine(repository, "placeholder-art"), Path.Combine(product, "content", "placeholder-art"));
        Assert.Null(ContentPacker.Pack(product, Path.Combine(page, "product.rpak")));

        string site = Path.Combine(scratch.Root, "site");
        (int code, string printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("sample-crypt was checked with classic 0.0.9, but in the browser it would load classic 0.1.0", printed, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(site, "index.html")));

        // Required exactly, it goes beside the page's 0.1.0 and the export writes the page.
        RequireClassic(crypt, "0.0.9");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.True(code == 0, printed);
        Assert.Equal(["classic-0.0.9.rpak"], PageWorkspace.Read(Path.Combine(site, "modules"))!.Required);
    }

    [Fact]
    public void AWebExportNamesEachContainerByItsModuleSoTwoAlikeNamedFilesStayTwo()
    {
        // #11922: classic and placeholder-art 0.1.1 are both packed as module.rpak, in folders of their own.
        using TempModules scratch = new();
        string repository = Path.Combine(Rules.RepositoryRoot, "modules");
        string workspace = Path.Combine(scratch.Root, "workspace");
        string crypt = Path.Combine(workspace, "modules", "sample-crypt");
        CopyDirectory(Path.Combine(repository, "sample-crypt"), crypt);
        JsonNode manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(crypt, "module.json")))!;
        manifest["requires"]![0]!["version"] = "0.1.1";
        manifest["requires"]![1]!["version"] = "0.1.1";
        File.WriteAllText(Path.Combine(crypt, "module.json"), manifest.ToJsonString());
        foreach ((string id, string folder) in new[] { ("classic", "deps-rules"), ("placeholder-art", "deps-art") })
        {
            string copy = Path.Combine(scratch.Root, "src", id);
            CopyKept(Path.Combine(repository, id), copy);
            SetVersion(copy, "0.1.1");
            Directory.CreateDirectory(Path.Combine(workspace, folder));
            EngineContentTests.Pack(copy, scratch, Path.Combine(workspace, folder, "module.rpak"));
        }

        WriteWorkspace(workspace, ["modules/sample-crypt"], "modules", "deps-rules", "deps-art");
        string page = Path.Combine(scratch.Root, "page");
        WritePage(scratch, TalesVersion.EngineVersion);
        string product = Path.Combine(scratch.Root, "product");
        CopyKept(Path.Combine(repository, "classic"), Path.Combine(product, "content", "classic"));
        CopyKept(Path.Combine(repository, "placeholder-art"), Path.Combine(product, "content", "placeholder-art"));
        Assert.Null(ContentPacker.Pack(product, Path.Combine(page, "product.rpak")));

        string site = Path.Combine(scratch.Root, "site");
        (int code, string printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page);
        Assert.True(code == 0, printed);
        Assert.Equal(["classic-0.1.1.rpak", "placeholder-art-0.1.1.rpak"], PageWorkspace.Read(Path.Combine(site, "modules"))!.Required.Order(StringComparer.Ordinal));
        Assert.Equal(File.ReadAllBytes(Path.Combine(workspace, "deps-rules", "module.rpak")), File.ReadAllBytes(Path.Combine(site, "modules", "classic-0.1.1.rpak")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(workspace, "deps-art", "module.rpak")), File.ReadAllBytes(Path.Combine(site, "modules", "placeholder-art-0.1.1.rpak")));
        Assert.False(File.Exists(Path.Combine(site, "modules", "module.rpak")));

        // #11967: a playtest page packed from the workspace carries both too, and opens the campaign.
        string packed = Path.Combine(scratch.Root, "playtest", "workspace");
        (code, printed) = CampaignTests.Run(scratch, "workspace", "pack", workspace, "--out", packed);
        Assert.True(code == 0, printed);
        Assert.Equal(["classic-0.1.1.rpak", "placeholder-art-0.1.1.rpak"], PageWorkspace.Read(packed)!.Required.Order(StringComparer.Ordinal));
        Assert.Equal(File.ReadAllBytes(Path.Combine(workspace, "deps-art", "module.rpak")), File.ReadAllBytes(Path.Combine(packed, "placeholder-art-0.1.1.rpak")));
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(problems =>
            {
                List<ProductContentBundle> modules = [];
                WorkspaceModules.OpenInstalledByPage(engine.Content, packed, modules, problems);
                return modules;
            });
            List<string> problems = [];
            IReadOnlyList<CampaignChoice> campaigns = library.Campaigns(problems);
            Assert.True(problems.Count == 0, string.Join("\n", problems));
            ModuleSet set = library.Load(Assert.Single(campaigns, campaign => campaign.Title == "The Sample Crypt").Bundle, []);
            Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(diagnostic => diagnostic.Message)));
        });
    }

    [Fact]
    public void AWebExportRefusesCampaignsCheckedWithDifferentCopiesOfOneVersion()
    {
        // #11922: campaign a is checked with the stock placeholder-art 0.1.0 (the page's own, so not carried) and
        // campaign b with a repaint of 0.1.0, each from its own tales.json. The page can hold one copy: b's would replace a's.
        using TempModules scratch = new();
        string repository = Path.Combine(Rules.RepositoryRoot, "modules");
        string workspace = Path.Combine(scratch.Root, "workspace");
        string repaint = Path.Combine(scratch.Root, "src", "placeholder-art");
        CopyKept(Path.Combine(repository, "placeholder-art"), repaint);
        File.AppendAllText(Directory.EnumerateFiles(repaint, "*.png", SearchOption.AllDirectories).Order(StringComparer.Ordinal).First(), "repainted");
        foreach ((string folder, string id, string art) in new[] { ("a", "sample-crypt", Path.Combine(repository, "placeholder-art")), ("b", "later-crypt", repaint) })
        {
            string campaign = Path.Combine(workspace, folder, id);
            CopyDirectory(Path.Combine(repository, "sample-crypt"), campaign);
            if (id != "sample-crypt")
            {
                ReIdAndTitle(campaign, id, "The Later Crypt");
            }

            Directory.CreateDirectory(Path.Combine(workspace, folder, "deps"));
            EngineContentTests.Pack(Path.Combine(repository, "classic"), scratch, Path.Combine(workspace, folder, "deps", "classic-0.1.0.rpak"));
            EngineContentTests.Pack(art, scratch, Path.Combine(workspace, folder, "deps", "placeholder-art-0.1.0.rpak"));
            scratch.Write(Path.Combine("workspace", folder, "tales.json"), """{ "modules": ["deps"] }""");
        }

        WriteWorkspace(workspace, ["a/sample-crypt", "b/later-crypt"], "a", "b");
        string page = Path.Combine(scratch.Root, "page");
        WritePage(scratch, TalesVersion.EngineVersion);
        string product = Path.Combine(scratch.Root, "product");
        CopyKept(Path.Combine(repository, "classic"), Path.Combine(product, "content", "classic"));
        CopyKept(Path.Combine(repository, "placeholder-art"), Path.Combine(product, "content", "placeholder-art"));
        Assert.Null(ContentPacker.Pack(product, Path.Combine(page, "product.rpak")));

        string site = Path.Combine(scratch.Root, "site");
        (int code, string printed) = CampaignTests.Run(scratch, "workspace", "export", workspace, "--web", site, "--page", page, "--start", "sample-crypt");
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("sample-crypt was checked with placeholder-art 0.1.0", printed, StringComparison.Ordinal);
        Assert.Contains("would load another copy of that version", printed, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(site, "index.html")));
    }

    [Fact]
    public void AWebExportOfAWorkspaceWithoutAnAuthoringSectionSaysWhatItLacks()
    {
        using TempModules scratch = new();
        scratch.Write("workspace/tales.json", """{ "modules": ["modules"] }""");
        Directory.CreateDirectory(Path.Combine(scratch.Root, "workspace", "modules"));
        (int code, string printed) = CampaignTests.Run(scratch, "workspace", "export", Path.Combine(scratch.Root, "workspace"), "--web", Path.Combine(scratch.Root, "site"), "--json");
        Assert.Equal(TalesCli.Invalid, code);
        using JsonDocument json = JsonDocument.Parse(printed);
        Assert.Contains(json.RootElement.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("rule").GetString() == "workspace.authoring.required");
    }

    private static void WriteWorkspace(string workspace, string[] authored, params string[] modules)
    {
        File.WriteAllText(Path.Combine(workspace, "tales.json"), new JsonObject
        {
            ["modules"] = new JsonArray(modules.Select(module => (JsonNode)module).ToArray()),
            ["authoring"] = new JsonObject
            {
                ["modules"] = new JsonArray(authored.Select(module => (JsonNode)module).ToArray()),
                ["staging"] = ".tales/staged",
                ["exports"] = "exports",
            },
        }.ToJsonString());
    }

    private static void WritePage(TempModules scratch, string pair, bool liveDebug = false)
    {
        scratch.Write("page/product-bootstrap.json", new JsonObject
        {
            ["engine"] = new JsonObject { ["pair"] = pair },
            ["liveDebug"] = liveDebug,
            ["product"] = new JsonObject { ["id"] = "rusty-tales", ["title"] = "Rusty Tales" },
        }.ToJsonString());
    }

    /// <summary>The files a module's bundle keeps, as a page's build copies them.</summary>
    private static void CopyKept(string module, string destination)
    {
        DirectoryModuleSource source = new(module);
        foreach (string file in source.ListFiles(null, []))
        {
            string target = Path.Combine(destination, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source.PathOf(file), target);
        }
    }

    private static void RequireClassic(string module, string version)
    {
        string manifest = Path.Combine(module, "module.json");
        JsonNode node = JsonNode.Parse(File.ReadAllText(manifest))!;
        node["requires"]![0]!["version"] = version;
        File.WriteAllText(manifest, node.ToJsonString());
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
