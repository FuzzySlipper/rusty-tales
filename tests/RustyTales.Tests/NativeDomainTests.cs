using System.Diagnostics;
using RustyTales.Bake;
using RustyTales.Cli;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;
using Volley.Native;
using Volley.Native.Game;

namespace RustyTales.Tests;

/// <summary>
/// Baked native module domains, proved with the volley fixture workspace
/// (tests/Fixtures/volley-workspace): a module outside modules/ whose
/// native/ C# domain adds a definition type, commands, a save section, a
/// generator step and a figure renderer kind, and whose native/game/ draws
/// that kind. The tests register the domain the way a bake does; the bake
/// itself (the tool and its MSBuild targets) is checked on its outputs and,
/// with the determinism lint, by a real build.
/// </summary>
public sealed class NativeDomainTests
{
    private static readonly string VolleyWorkspace = Path.Combine(Rules.RepositoryRoot, "tests", "Fixtures", "volley-workspace");
    private static readonly string LintWorkspace = Path.Combine(Rules.RepositoryRoot, "tests", "Fixtures", "lint-workspace");
    private static readonly string Volley = Path.Combine(VolleyWorkspace, "modules", "volley");
    private static readonly string Tale = Path.Combine(VolleyWorkspace, "modules", "volley-tale");
    private static readonly DomainRegistry Baked = TalesDomains.Build([new VolleyDomain()]);

    private const string Drill = """
        load volley:musket
        load volley:musket
        fire volley:musket   # one step short
        load volley:musket
        load volley:pistol
        """;

    private const string Again = """
        load volley:musket   # already loaded: the save kept the drill
        fire volley:musket
        load volley:musket
        load volley:musket
        load volley:musket
        fire volley:musket
        fire volley:pistol
        """;

    [Fact]
    public void A_baked_domain_validates_generates_and_plays_with_its_drill_kept_across_a_save()
    {
        using TempModules scratch = new();
        scratch.Write("drill.script", Drill);
        scratch.Write("again.script", Again);
        string tale = VolleyCopy.Into(scratch);

        Golden.Verify("native-volley.txt", CliTranscript.RunUnder(Baked, scratch.Root,
            ["module", "validate", tale],
            ["gen", "run", "trenches", "--module", tale, "--seed", "7"],
            ["play", "--campaign", tale, "--seed", "3", "--script", "drill.script", "--save", "drill.json"],
            ["play", "--campaign", tale, "--load", "drill.json", "--script", "again.script"],
            ["schema", "firearm"]));
    }

    [Fact]
    public void A_save_mid_drill_resumes_exactly_as_an_unbroken_run()
    {
        using TempModules scratch = new();
        scratch.Write("drill.script", Drill);
        scratch.Write("again.script", Again);
        scratch.Write("whole.script", Drill + "\n" + Again);
        string tale = VolleyCopy.Into(scratch);
        Assert.Equal(0, Tales(scratch, "module", "validate", tale).Code);

        Assert.Equal(0, Tales(scratch, "play", "--campaign", tale, "--seed", "5", "--script", "whole.script", "--save", "whole.json").Code);
        Assert.Equal(0, Tales(scratch, "play", "--campaign", tale, "--seed", "5", "--script", "drill.script", "--save", "half.json").Code);
        string half = File.ReadAllText(Path.Combine(scratch.Root, "half.json"));
        Assert.Contains("\"volley\"", half, StringComparison.Ordinal);
        Assert.Contains("\"volley:musket\": 3", half, StringComparison.Ordinal);

        Assert.Equal(0, Tales(scratch, "play", "--campaign", tale, "--load", "half.json", "--script", "again.script", "--save", "resumed.json").Code);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
    }

    [Fact]
    public void A_module_whose_domain_is_not_baked_says_how_to_bake_it()
    {
        using StringWriter output = new();
        int code = TalesCli.Run(["module", "validate", Tale], output, VolleyWorkspace);

        Assert.Equal(TalesCli.Invalid, code);
        string text = output.ToString();
        Assert.Contains("native.not-baked", text, StringComparison.Ordinal);
        Assert.Contains("Volley.Native.VolleyDomain", text, StringComparison.Ordinal);
        Assert.Contains($"-p:TalesWorkspaces={VolleyWorkspace}", text, StringComparison.Ordinal);
        Assert.Contains("TALES_BAKE=1 node tales.mjs build", text, StringComparison.Ordinal);

        // It stops there, rather than as every firearm whose type it doesn't know.
        Assert.DoesNotContain("firearm", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_manifest_declares_the_native_domain_and_reports_a_malformed_one()
    {
        ModuleManifest manifest = ManifestReader.Read(Volley, [])!;
        Assert.Equal("Volley.Native.VolleyDomain", manifest.Native!.Domain);
        Assert.Equal("Volley.Native.Game.VolleyRenderers", manifest.Native.Game);
        Assert.Equal("^0.1.0", manifest.Native.Sdk!.Text);

        using TempModules modules = new();
        string bad = modules.Manifest("bad", """
            { "format": 1, "id": "bad", "kind": "extension", "version": "0.1.0", "title": "Bad", "requires": [], "provenance": "Test.",
              "native": { "domain": "VolleyDomain", "game": 3, "sdk": "soon", "entry": "x" } }
            """);
        List<ModuleDiagnostic> problems = [];
        Assert.Null(ManifestReader.Read(bad, problems));
        Assert.Contains(problems, problem => problem.Rule == "manifest.native.type" && problem.JsonPath == "$.native.domain");
        Assert.Contains(problems, problem => problem.Rule == "manifest.native.type" && problem.JsonPath == "$.native.game");
        Assert.Contains(problems, problem => problem.Rule == "manifest.native.sdk" && problem.JsonPath == "$.native.sdk");
        Assert.Contains(problems, problem => problem.Rule == "manifest.unknown-field" && problem.JsonPath == "$.native.entry");
    }

    [Fact]
    public void Baking_lists_a_workspaces_native_sources_and_registers_them_by_name()
    {
        List<ModuleDiagnostic> problems = [];
        List<BakedModule> modules = Baking.Find([VolleyWorkspace], problems);
        Assert.Empty(problems);
        BakedModule volley = Assert.Single(modules);
        Assert.Equal("volley", volley.Manifest.Id);

        string native = Path.Combine(Volley, "native");
        Assert.Equal(
            ["DrillSection.cs", "Firearms.cs", Path.Combine("Procgen", "TrenchStep.cs"), "VolleyDomain.cs"],
            Baking.Sources(volley, BakeHalf.Domains).Select(file => Path.GetRelativePath(native, file)));
        Assert.Equal([Path.Combine("game", "VolleyRenderers.cs")], Baking.Sources(volley, BakeHalf.Game).Select(file => Path.GetRelativePath(native, file)));
        Assert.Contains("new global::Volley.Native.VolleyDomain(),", Baking.Generated(modules, BakeHalf.Domains), StringComparison.Ordinal);
        Assert.Contains("global::Volley.Native.Game.VolleyRenderers.Register(renderers);", Baking.Generated(modules, BakeHalf.Game), StringComparison.Ordinal);

        // The tool rewrites nothing that didn't change, so a build stays incremental.
        using TempModules scratch = new();
        string output = Path.Combine(scratch.Root, "baked");
        Assert.Equal(0, BakeCommand.Run(["domains", output, VolleyWorkspace], TextWriter.Null));
        DateTime written = File.GetLastWriteTimeUtc(Path.Combine(output, "Baked.g.cs"));
        Assert.Equal(0, BakeCommand.Run(["domains", output, VolleyWorkspace], TextWriter.Null));
        Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(output, "Baked.g.cs")));
        Assert.Equal(native + "\n", File.ReadAllText(Path.Combine(output, "watch.txt")));

        // Naming a workspace twice bakes nothing twice.
        problems.Clear();
        Baking.Find([VolleyWorkspace, VolleyWorkspace], problems);
        Assert.Contains(problems, problem => problem.Rule == "bake.duplicate");
    }

    [Fact]
    public void Baking_reports_a_declared_domain_without_sources()
    {
        using TempModules scratch = new();
        scratch.Write("tales.json", """{ "modules": ["modules"], "authoring": { "modules": ["modules/hollow"], "staging": ".tales/staged", "exports": "exports" } }""");
        scratch.Manifest("modules/hollow", """
            { "format": 1, "id": "hollow", "kind": "extension", "version": "0.1.0", "title": "Hollow", "requires": [], "provenance": "Test.",
              "native": { "domain": "Hollow.Native.HollowDomain" } }
            """);

        using StringWriter output = new();
        Assert.Equal(1, BakeCommand.Run(["domains", Path.Combine(scratch.Root, "baked"), scratch.Root], output));
        Assert.Contains("error bake.no-sources", output.ToString(), StringComparison.Ordinal);
        Assert.Contains(Path.Combine(scratch.Root, "modules", "hollow", "native"), output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_baked_game_renderers_draw_every_kind_the_domain_declares()
    {
        RendererRegistry renderers = GameRenderers.BuiltIn();
        VolleyRenderers.Register(renderers);
        renderers.CheckAgainst(Baked);

        InvalidOperationException missing = Assert.Throws<InvalidOperationException>(() => GameRenderers.BuiltIn().CheckAgainst(Baked));
        Assert.Contains(Ranks.Kind, missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_workspace_records_the_tales_commit_it_builds_against()
    {
        using TempModules scratch = new();
        scratch.Write("tales.json", """{ "modules": ["modules"] }""");
        using StringWriter output = new();
        string commit = new('a', 40);
        int code = TalesCli.Run(["workspace", "pair", scratch.Root, "--commit", commit, "--repository", "https://example.invalid/rusty-tales.git"], output, scratch.Root);
        Assert.True(code == 0, output.ToString());

        List<ModuleDiagnostic> problems = [];
        Workspace workspace = Workspace.Read(scratch.Root, problems)!;
        Assert.Empty(problems);
        Assert.Equal(new TalesPairing("https://example.invalid/rusty-tales.git", commit), workspace.Tales);
        Assert.Contains("TALES_WORKSPACES", File.ReadAllText(Path.Combine(scratch.Root, "tales.mjs")), StringComparison.Ordinal);
        Assert.Contains(".tales/", File.ReadAllText(Path.Combine(scratch.Root, ".gitignore")), StringComparison.Ordinal);

        scratch.Write("tales.json", """{ "modules": ["modules"], "tales": { "repository": "", "commit": "main" } }""");
        problems.Clear();
        Assert.Null(Workspace.Read(scratch.Root, problems)?.Tales);
        Assert.Contains(problems, problem => problem.Rule == "workspace.tales.commit" && problem.JsonPath == "$.tales.commit");
        Assert.Contains(problems, problem => problem.Rule == "workspace.tales.repository");
    }

    [Theory]
    [InlineData(null, "", "")]
    [InlineData("0", "", "")]
    [InlineData("1", "", "true")]
    [InlineData(null, "-p:TalesWorkspaces=", "true")]
    public async Task Naming_a_workspace_to_play_bakes_nothing_unless_asked(string? bake, string option, string baking)
    {
        ProcessStartInfo start = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { RedirectStandardOutput = true };
        start.ArgumentList.Add("msbuild");
        start.ArgumentList.Add(Path.Combine(Rules.RepositoryRoot, "src", "RustyTales.Baked", "RustyTales.Baked.csproj"));
        start.ArgumentList.Add("-nodeReuse:false");
        start.ArgumentList.Add("-getProperty:TalesBaking");
        if (option.Length > 0)
        {
            start.ArgumentList.Add(option + VolleyWorkspace);
        }

        start.Environment["TALES_WORKSPACES"] = VolleyWorkspace;
        start.Environment["TALES_BAKE"] = bake;

        using Process evaluation = Process.Start(start)!;
        string output = await evaluation.StandardOutput.ReadToEndAsync();
        await evaluation.WaitForExitAsync();
        Assert.Equal((0, baking), (evaluation.ExitCode, output.Trim()));
    }

    [Fact]
    public async Task The_determinism_lint_reports_unseeded_random_and_the_wall_clock_in_baked_code()
    {
        using TempModules scratch = new();
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        ProcessStartInfo start = new(dotnet)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in new[]
        {
            "build", Path.Combine(Rules.RepositoryRoot, "src", "RustyTales.Baked", "RustyTales.Baked.csproj"),
            "-nologo", "-v", "q", "-nodeReuse:false",
            "-p:UseArtifactsOutput=true", $"-p:ArtifactsPath={Path.Combine(scratch.Root, "artifacts")}",
            $"-p:TalesWorkspaces={LintWorkspace}",
        })
        {
            start.ArgumentList.Add(argument);
        }

        using Process build = Process.Start(start)!;
        Task<string> error = build.StandardError.ReadToEndAsync();
        string output = await build.StandardOutput.ReadToEndAsync() + await error;
        await build.WaitForExitAsync();

        Assert.NotEqual(0, build.ExitCode);
        Assert.Contains("UnseededDomain.cs", output, StringComparison.Ordinal);
        Assert.Contains("error RS0030: The symbol 'Random' is banned", output, StringComparison.Ordinal);
        Assert.Contains("error RS0030: The symbol 'DateTime.Now' is banned", output, StringComparison.Ordinal);
    }

    private static (int Code, string Output) Tales(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, Baked);
        return (code, output.ToString());
    }
}
