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
    public void A_release_refuses_a_workspace_pinned_to_another_release_and_a_source_build_does_not()
    {
        using TempModules scratch = new();
        ModuleVersion other = new(TalesVersion.Current.Major, TalesVersion.Current.Minor, TalesVersion.Current.Patch + 1);
        scratch.Write("tales.json", $$"""{ "modules": ["modules"], "tales": { "version": "{{other}}" } }""");

        ModuleDiagnostic refused = ReleasePin.Check(["workspace", "build"], scratch.Root, fromRelease: true)!;
        Assert.Equal("workspace.tales.release", refused.Rule);
        Assert.Equal("$.tales.version", refused.JsonPath);
        Assert.Contains($"pins Tales {other}, but this is Tales {TalesVersion.Text}", refused.Message, StringComparison.Ordinal);
        Assert.Contains($"tales --install-release {other}", refused.Message, StringComparison.Ordinal);
        Assert.Null(ReleasePin.Check(["workspace", "build"], scratch.Root, fromRelease: false));

        scratch.Write("tales.json", $$"""{ "modules": ["modules"], "tales": { "version": "{{TalesVersion.Text}}" } }""");
        Assert.Null(ReleasePin.Check(["workspace", "build"], scratch.Root, fromRelease: true));
    }

    [Fact]
    public void The_pinned_workspace_is_the_one_a_command_names_in_any_argument_order_from_any_directory()
    {
        using TempModules scratch = new();
        scratch.Write("ws-a/tales.json", """{ "modules": ["modules"], "tales": { "version": "1.0.0" } }""");
        scratch.Write("ws-a/test.rpak", "an output from an earlier pack");
        scratch.Write("ws-b/tales.json", """{ "modules": ["modules"], "tales": { "version": "2.0.0" } }""");
        scratch.Write("ws-b/modules/camp/module.json", "{}");
        scratch.Write("ws-b/scripts/smoke.txt", "look");
        string a = Path.Combine(scratch.Root, "ws-a");
        string b = Path.Combine(scratch.Root, "ws-b", "tales.json");

        // From ws-a, whose own pin differs, wherever the module path sits among the options.
        Assert.Equal(b, ReleasePin.Manifest(["module", "pack", "../ws-b/modules/camp", "--output", "test.rpak"], a));
        Assert.Equal(b, ReleasePin.Manifest(["module", "pack", "--output", "test.rpak", "../ws-b/modules/camp"], a));
        Assert.Equal(b, ReleasePin.Manifest(["play", "--campaign", "../ws-b/modules/camp", "--seed", "1"], a));
        Assert.Equal(b, ReleasePin.Manifest(["play", "--seed", "1", "--script", "../ws-b/scripts/smoke.txt", "--campaign", "../ws-b/modules/camp"], a));
        Assert.Equal(b, ReleasePin.Manifest(["workspace", "build", "../ws-b"], a));

        // From outside any workspace, and with no path, the working directory decides.
        Assert.Equal(b, ReleasePin.Manifest(["play", "--campaign", "ws-b/modules/camp"], scratch.Root));
        Assert.Equal(Path.Combine(a, "tales.json"), ReleasePin.Manifest(["workspace", "build"], a));
        Assert.Null(ReleasePin.Manifest(["schema"], scratch.Root));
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
