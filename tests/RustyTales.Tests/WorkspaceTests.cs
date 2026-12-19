using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Tests;

public sealed class WorkspaceTests
{
    [Fact]
    public void ModuleNewRejectsAMissingConfiguredWorkspaceDirectory()
    {
        using TempModules scratch = new();
        scratch.Write("tales.json", """
            { "modules": ["missing-modules"] }
            """);
        using StringWriter output = new();

        int code = TalesCli.Run(["module", "new", "ruleset", "oops", "--json"], output, scratch.Root);

        Assert.Equal(TalesCli.Invalid, code);
        using JsonDocument json = JsonDocument.Parse(output.ToString());
        JsonElement diagnostic = Assert.Single(json.RootElement.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("search.not-found", diagnostic.GetProperty("rule").GetString());
        Assert.Equal("tales.json", diagnostic.GetProperty("file").GetString());
        Assert.Equal("$.modules[0]", diagnostic.GetProperty("jsonPath").GetString());
        Assert.False(Directory.Exists(Path.Combine(scratch.Root, "oops")));
        Assert.False(Directory.Exists(Path.Combine(scratch.Root, "missing-modules", "oops")));
    }

    [Fact]
    public void CliWorkspaceInspectMissingManifestNamesTheFix()
    {
        using TempModules scratch = new();
        using StringWriter output = new();

        int code = TalesCli.Run(["workspace", "inspect", "--json"], output, scratch.Root);

        Assert.Equal(TalesCli.Invalid, code);
        using JsonDocument json = JsonDocument.Parse(output.ToString());
        Assert.Equal("workspace.not-found", json.RootElement.GetProperty("diagnostics")[0].GetProperty("rule").GetString());
        Assert.Contains("tales workspace new", json.RootElement.GetProperty("diagnostics")[0].GetProperty("message").GetString());
    }

    [Fact]
    public void WorkspaceSchemaDescribesAuthoringFieldsAndEditableRoots()
    {
        using TempModules scratch = new();
        using StringWriter output = new();

        int code = TalesCli.Run(["schema", "workspace", "--json"], output, scratch.Root);

        Assert.Equal(TalesCli.Ok, code);
        using JsonDocument json = JsonDocument.Parse(output.ToString());
        Assert.Equal("tales.json", json.RootElement.GetProperty("file").GetString());
        Assert.Contains(json.RootElement.GetProperty("fields").EnumerateArray(), field => field.GetProperty("name").GetString() == "authoring");
        Assert.Contains("canon", json.RootElement.GetProperty("editableDirectories").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(".tales/staged", json.RootElement.GetProperty("generatedDirectories")[0].GetString());
    }

    [Fact]
    public void ScaffoldCreatesTheEditableAndGeneratedWorkspaceLayout()
    {
        using TempModules scratch = new();
        List<ModuleDiagnostic> diagnostics = [];

        Workspace? workspace = WorkspaceScaffold.Create(Path.Combine(scratch.Root, "campaign"), diagnostics);

        Assert.Empty(diagnostics);
        Assert.NotNull(workspace);
        Assert.Equal(["modules"], workspace!.ModulePaths.Select(path => path.Entry));
        Assert.Empty(workspace.Authoring!.ModulePaths);
        Assert.Equal(".tales/staged", workspace.Authoring.Staging.Entry);
        Assert.Equal("exports", workspace.Authoring.Exports.Entry);
        foreach (string directory in Workspace.EditableDirectoryNames.Append("modules").Append(".tales/staged").Append("exports"))
        {
            Assert.True(Directory.Exists(Path.Combine(workspace.RootDirectory, directory)), directory);
        }
    }

    [Fact]
    public void A_new_workspace_pins_the_tales_release_that_made_it_and_a_bad_pin_is_reported()
    {
        using TempModules scratch = new();
        List<ModuleDiagnostic> diagnostics = [];
        Workspace workspace = WorkspaceScaffold.Create(Path.Combine(scratch.Root, "campaign"), diagnostics)!;
        Assert.Empty(diagnostics);
        Assert.Equal(TalesVersion.Current, workspace.TalesRelease);
        Assert.Null(workspace.Tales);

        using StringWriter inspected = new();
        Assert.Equal(0, TalesCli.Run(["workspace", "inspect", workspace.RootDirectory, "--json"], inspected, scratch.Root));
        Assert.Equal(TalesVersion.Text, JsonDocument.Parse(inspected.ToString()).RootElement.GetProperty("workspace").GetProperty("talesRelease").GetString());

        scratch.Write("campaign/tales.json", """{ "modules": ["modules"], "tales": { "version": "latest", "commit": "main" } }""");
        diagnostics.Clear();
        Workspace? bad = Workspace.Read(workspace.RootDirectory, diagnostics);
        Assert.Null(bad?.TalesRelease);
        Assert.Contains(diagnostics, problem => problem.Rule == "workspace.tales.version" && problem.JsonPath == "$.tales.version");
        Assert.Contains(diagnostics, problem => problem.Rule == "workspace.tales.unknown-field" && problem.JsonPath == "$.tales.commit");
    }

    [Fact]
    public void A_release_hands_a_command_on_a_workspace_pinned_elsewhere_to_the_launcher_or_refuses_it()
    {
        using TempModules scratch = new();
        ModuleVersion other = new(TalesVersion.Current.Major, TalesVersion.Current.Minor, TalesVersion.Current.Patch + 1);
        scratch.Write("tales.json", $$"""{ "modules": ["modules"], "tales": { "version": "{{other}}" } }""");
        string[] build = ["workspace", "build"];

        // Run directly: refused, naming the pinned release.
        using StringWriter refusedText = new();
        Assert.NotEqual(0, ReleasePin.Route(build, scratch.Root, fromRelease: true, handoff: null, new Output(refusedText, scratch.Root, json: false)));
        Assert.Contains("workspace.tales.release", refusedText.ToString(), StringComparison.Ordinal);
        Assert.Contains($"pins Tales {other}, but this is Tales {TalesVersion.Text}", refusedText.ToString(), StringComparison.Ordinal);
        Assert.Contains($"tales --install-release {other}", refusedText.ToString(), StringComparison.Ordinal);

        // Run by the launcher: the pinned version goes to the hand-off file, and nothing is printed.
        string handoff = Path.Combine(scratch.Root, "handoff");
        using StringWriter handedText = new();
        Assert.Equal(ReleasePin.HandoffExitCode, ReleasePin.Route(build, scratch.Root, fromRelease: true, handoff, new Output(handedText, scratch.Root, json: false)));
        Assert.Equal(other.ToString(), File.ReadAllText(handoff).Trim());

        // Help and --version through the launcher describe the pinned release; run directly, this one.
        foreach (string[] describe in new[] { new[] { "--version", "--json" }, ["help"], [] })
        {
            File.Delete(handoff);
            Assert.Equal(ReleasePin.HandoffExitCode, ReleasePin.Route(describe, scratch.Root, fromRelease: true, handoff, new Output(handedText, scratch.Root, json: false)));
            Assert.Equal(other.ToString(), File.ReadAllText(handoff).Trim());
            Assert.Null(ReleasePin.Route(describe, scratch.Root, fromRelease: true, handoff: null, new Output(handedText, scratch.Root, json: false)));
        }

        Assert.Equal("", handedText.ToString());

        // A source build, and a workspace pinned to this release, run the command here.
        using StringWriter quiet = new();
        Assert.Null(ReleasePin.Route(build, scratch.Root, fromRelease: false, handoff: null, new Output(quiet, scratch.Root, json: false)));
        scratch.Write("tales.json", $$"""{ "modules": ["modules"], "tales": { "version": "{{TalesVersion.Text}}" } }""");
        Assert.Null(ReleasePin.Route(build, scratch.Root, fromRelease: true, handoff: null, new Output(quiet, scratch.Root, json: false)));
    }

    // ws-a pins 1.0.0 and ws-b 2.0.0; ws-0 pins 0.1.0 and holds a packed campaign. Each case is
    // (directory under the scratch root to run from, arguments, the pin that should apply or null).
    private static readonly (string From, string[] Args, string? Pin)[] PinCases =
    [
        ("ws-a", ["module", "pack", "../ws-b/modules/camp", "--output", "test.rpak"], "2.0.0"),
        ("ws-a", ["module", "pack", "--output", "test.rpak", "../ws-b/modules/camp"], "2.0.0"),
        ("ws-a", ["module", "inspect", "--trace", "--modules", "../ws-a/modules", "../ws-b/modules/camp"], "2.0.0"),
        ("outside", ["play", "--modules", "../ws-a/modules", "--campaign", "../ws-b/modules/camp"], "2.0.0"),
        ("outside", ["play", "--campaign", "../ws-b/modules/camp", "--modules", "../ws-a/modules"], "2.0.0"),
        ("outside", ["play", "--campaign", "../ws-0/exports/smoke-0.1.0.rpak", "--modules", "../ws-b/modules"], "0.1.0"),
        ("outside", ["play", "--modules", "../ws-b/modules", "--campaign", "../ws-0/exports/smoke-0.1.0.rpak"], "0.1.0"),
        ("ws-a", ["sim", "duel", "--modules", "../ws-a/modules", "--module", "../ws-b/modules/camp"], "2.0.0"),
        ("ws-a", ["workspace", "pack", "--out", "../ws-0/page", "../ws-b"], "2.0.0"),
        ("ws-a", ["workspace", "export", "--web", "../ws-0/site", "--page", "../ws-0/page", "../ws-b"], "2.0.0"),
        ("ws-a", ["workspace", "--start", "camp", "export", "--web", "../ws-0/site", "../ws-b"], "2.0.0"),
        ("ws-a", ["workspace", "new", "../ws-b/sub", "--kit", "tactical-dungeon"], "2.0.0"),
        ("ws-a", ["module", "new", "ruleset", "new-rules", "--dir", "../ws-b/modules"], "2.0.0"),
        ("ws-a", ["module", "new", "--dir", "../ws-b/modules", "ruleset", "new-rules"], "2.0.0"),
        ("ws-b", ["module", "new", "ruleset", "new-rules", "--dir", "../ws-a/modules", "--dir", "../ws-0/modules"], "0.1.0"),
        ("ws-a", ["module", "new", "ruleset", "new-rules"], "1.0.0"),
        ("ws-a", ["play", "--campaign", "test.rpak", "--campaign", "../ws-b/modules/camp"], "2.0.0"),
        ("outside", ["play", "--campaign", "../ws-b/modules/camp", "--campaign", "../ws-0/exports/smoke-0.1.0.rpak"], "0.1.0"),
        ("ws-a", ["workspace", "launch", "../ws-b", "--json"], "2.0.0"),
        ("ws-a", ["workspace", "--json", "launch", "../ws-b"], "2.0.0"),
        ("ws-a", ["workspace", "--out", "../ws-a/page", "pack", "../ws-b"], "2.0.0"),
        ("ws-b", ["workspace", "--json", "build"], "2.0.0"),
        ("ws-a", ["workspace", "build"], "1.0.0"),
        ("ws-a", ["play", "--modules", "../ws-b/modules", "--seed", "1"], "1.0.0"),
        ("outside", ["schema"], null),
    ];

    private static string PinScratch(TempModules scratch)
    {
        scratch.Write("ws-a/tales.json", """{ "modules": ["modules"], "tales": { "version": "1.0.0" } }""");
        scratch.Write("ws-a/test.rpak", "an output from an earlier pack");
        scratch.Write("ws-a/modules/rules/module.json", "{}");
        scratch.Write("ws-b/tales.json", """{ "modules": ["modules"], "tales": { "version": "2.0.0" } }""");
        scratch.Write("ws-b/modules/camp/module.json", "{}");
        scratch.Write("ws-0/tales.json", """{ "modules": ["modules"], "tales": { "version": "0.1.0" } }""");
        scratch.Write("ws-0/exports/smoke-0.1.0.rpak", "a packed campaign");
        scratch.Write("ws-0/page/index.html", "");
        scratch.Write("outside/notes.txt", "");
        return scratch.Root;
    }

    [Fact]
    public void The_pinned_workspace_is_the_one_the_command_acts_on_never_a_dependency_directory()
    {
        using TempModules scratch = new();
        string root = PinScratch(scratch);
        foreach ((string from, string[] args, string? pin) in PinCases)
        {
            string? manifest = ReleasePin.Manifest(args, Path.Combine(root, from));
            string? found = manifest is null ? null : Workspace.Read(manifest, [])!.TalesRelease?.ToString();
            Assert.True(pin == found, $"{string.Join(' ', args)} from {from}: expected {pin ?? "no pin"}, got {found ?? "no pin"}.");
        }
    }

    [Fact]
    public void The_shell_launcher_runs_the_release_a_command_is_handed_to()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Stand-in releases: 1.0.0, the default, hands any command naming ../ws-b to 2.0.0 the way
        // a real release's ReleasePin.Route does; every release reports what ran, and with what.
        using TempModules scratch = new();
        scratch.Write("cache/default", "1.0.0\n");
        scratch.Write("cache/pairs/1.0.0/tales", """
            #!/bin/sh
            for arg in "$@"; do
              case "$arg" in
                *ws-b*) if [ -n "${TALES_HANDOFF:-}" ]; then echo 2.0.0 > "$TALES_HANDOFF"; exit 3; fi; echo "refused"; exit 1 ;;
              esac
            done
            echo "1.0.0 ran $*"
            exit 7
            """);
        scratch.Write("cache/pairs/2.0.0/tales", """
            #!/bin/sh
            echo "2.0.0 ran $* handoff=${TALES_HANDOFF:-none}"
            """);
        foreach (string version in new[] { "1.0.0", "2.0.0" })
        {
            File.SetUnixFileMode(Path.Combine(scratch.Root, "cache", "pairs", version, "tales"), (UnixFileMode)0b111_101_101);
        }

        string temp = Path.Combine(scratch.Root, "tmp");
        Directory.CreateDirectory(temp);
        (string Output, int Code) Run(string? talesVersion, params string[] args)
        {
            System.Diagnostics.ProcessStartInfo start = new("sh") { WorkingDirectory = scratch.Root, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Path.Combine(Rules.RepositoryRoot, "scripts", "release", "tales.sh"));
            foreach (string arg in args)
            {
                start.ArgumentList.Add(arg);
            }

            start.Environment["TALES_CACHE"] = Path.Combine(scratch.Root, "cache");
            start.Environment["TMPDIR"] = temp;
            start.Environment.Remove("TALES_VERSION");
            start.Environment.Remove("TALES_HANDOFF");
            if (talesVersion is not null)
            {
                start.Environment["TALES_VERSION"] = talesVersion;
            }

            using System.Diagnostics.Process run = System.Diagnostics.Process.Start(start)!;
            string output = run.StandardOutput.ReadToEnd().Trim();
            run.StandardError.ReadToEnd();
            run.WaitForExit();
            return (output, run.ExitCode);
        }

        Assert.Equal(("2.0.0 ran workspace --json launch ../ws-b handoff=none", 0), Run(null, "workspace", "--json", "launch", "../ws-b"));
        Assert.Equal(("1.0.0 ran workspace build", 7), Run(null, "workspace", "build"));
        Assert.Equal(("refused", 1), Run("1.0.0", "play", "--campaign", "../ws-b/modules/camp"));
        Assert.Equal(("2.0.0 ran schema handoff=none", 0), Run("2.0.0", "schema"));
        Assert.Empty(Directory.GetFiles(temp));
    }

    [Fact]
    public void Workspace_launch_from_a_source_build_says_how_to_play_the_workspace_instead()
    {
        using TempModules scratch = new();
        scratch.Write("tales.json", """{ "modules": ["modules"] }""");
        using StringWriter output = new();

        int code = TalesCli.Run(["workspace", "launch", scratch.Root], output, scratch.Root);

        Assert.Equal(TalesCli.Usage, code);
        Assert.Contains("TALES_WORKSPACES=<workspace> rusty dev", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CliWorkspaceInspectListsAuthoredModulesAndEditableRoots()
    {
        using TempModules scratch = new();
        string workspaceRoot = Path.Combine(scratch.Root, "campaign");
        List<ModuleDiagnostic> createdDiagnostics = [];
        Workspace workspace = WorkspaceScaffold.Create(workspaceRoot, createdDiagnostics)!;
        ModuleScaffold.Create(Path.Combine(workspaceRoot, "modules"), ModuleKind.Campaign, "brugh", "Brugh", "Original content.", [], []);
        File.WriteAllText(workspace.ManifestPath, """
            {
              "modules": ["modules"],
              "authoring": {
                "modules": ["modules/brugh"],
                "staging": ".tales/staged",
                "exports": "exports"
              }
            }
            """);

        using StringWriter output = new();
        int code = TalesCli.Run(["workspace", "inspect", workspaceRoot, "--json"], output, scratch.Root);

        Assert.Equal(TalesCli.Ok, code);
        using JsonDocument json = JsonDocument.Parse(output.ToString());
        JsonElement inspection = json.RootElement.GetProperty("workspace");
        Assert.Equal("campaign/modules/brugh", inspection.GetProperty("authoring").GetProperty("modules")[0].GetProperty("path").GetString());
        Assert.Equal("brugh", inspection.GetProperty("authoring").GetProperty("modules")[0].GetProperty("id").GetString());
        Assert.Contains(inspection.GetProperty("editable").EnumerateArray(), directory => directory.GetProperty("name").GetString() == "canon" && directory.GetProperty("exists").GetBoolean());
        Assert.Equal("campaign/.tales/staged", inspection.GetProperty("authoring").GetProperty("staging").GetString());
    }

    [Fact]
    public void ModulesOnlyWorkspaceRemainsValidAndAuthoringJsonStaysOutsideRuntimeModules()
    {
        using TempModules scratch = new();
        string module = scratch.Module("rules", "ruleset", directory: "modules/rules");
        scratch.Write("tales.json", """
            { "modules": ["modules"] }
            """);
        scratch.Write("canon/story.json", """{ "title": "Editable story" }""");

        List<ModuleDiagnostic> diagnostics = [];
        Workspace? workspace = Workspace.Find(Path.Combine(scratch.Root, "modules", "rules"), diagnostics);
        ModuleSet set = ModuleLoader.Load(module, []);

        Assert.Empty(diagnostics);
        Assert.NotNull(workspace);
        Assert.Null(workspace!.Authoring);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(diagnostic => diagnostic.Message)));
    }

    [Fact]
    public void AuthoringContractDiagnosticsNameTheBrokenJsonPath()
    {
        using TempModules scratch = new();
        scratch.Write("tales.json", """
            {
              "modules": ["modules"],
              "authoring": { "modules": ["modules/source"], "staging": ".tales/staged" }
            }
            """);
        List<ModuleDiagnostic> diagnostics = [];

        Workspace? workspace = Workspace.Read(Path.Combine(scratch.Root, "tales.json"), diagnostics);

        Assert.NotNull(workspace);
        ModuleDiagnostic missing = Assert.Single(diagnostics, diagnostic => diagnostic.Rule == "workspace.authoring.exports");
        Assert.Equal("$.authoring.exports", missing.JsonPath);
        Assert.Contains("exports", missing.Message, StringComparison.Ordinal);
    }
}
