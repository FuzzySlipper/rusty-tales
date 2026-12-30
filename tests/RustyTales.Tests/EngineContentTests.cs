using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;

using RustyTales.Game;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Modules read from Engine content containers (the bundle surface the Game
/// uses) behave exactly like the same modules read from directories.
/// </summary>
public sealed class EngineContentTests
{
    private static readonly string[] SampleSet = ["classic", "placeholder-art", "sample-crypt"];

    [Fact]
    public void WhatAModulesRustyExcludeLeavesOutIsOutOfItsFilesAndContainer()
    {
        using TempModules scratch = new();
        string art = scratch.Module("art", "assets");
        string bare = scratch.Module("art", "assets", directory: "bare");
        foreach (string module in new[] { art, bare })
        {
            Directory.CreateDirectory(Path.Combine(module, "sprites"));
            File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(module, "sprites", "y.png"));
        }

        File.WriteAllText(Path.Combine(art, BundleExclusions.FileName), BundleExclusions.Standard + "drafts/*.png\n");
        scratch.Write("art/source/x.png", "a painting");
        scratch.Write("art/source/puppets/guard/build/puppet.clm", "tool output");
        scratch.Write("art/sprites/Thumbs.db", "Explorer");
        scratch.Write("art/drafts/a.png", "a draft");
        scratch.Write("art/drafts/keep/b.png", "kept: * matches one segment");
        scratch.Write("bare/drafts/keep/b.png", "kept: * matches one segment");

        DirectoryModuleSource source = new(art);
        Assert.Equal(["drafts/keep/b.png", "module.json", "sprites/y.png"], source.ListFiles("art", []));
        Assert.False(source.Contains("source/x.png"));
        Assert.Null(source.Identity);
        Assert.Equal(KeptContent.Of(bare), KeptContent.Of(source));

        // The Engine packs the same files the directory keeps.
        string container = Pack(art, scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            using ProductContentBundle bundle = ProductContentBundle.OpenContainer(engine.Content, container);
            Assert.Equal(KeptContent.Of(source), KeptContent.Of(new BundleModuleSource(bundle)));
            Assert.DoesNotContain(bundle.Entries.ToArray(), entry => entry.Path.StartsWith("source/", StringComparison.Ordinal));
        });

        // An asset can't point at a file the module leaves out.
        scratch.Write("art/a.json", """{ "type": "asset", "id": "a", "media": "image", "file": "drafts/a.png" }""");
        ModuleDiagnostic diagnostic = Assert.Single(ModuleLoader.Load(art, []).Diagnostics);
        Assert.Equal(("asset.file", "$.file"), (diagnostic.Rule, diagnostic.JsonPath));
        Assert.Contains(BundleExclusions.FileName, diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CampaignFromContainersPlaysAndSavesLikeDirectories()
    {
        using TempModules scratch = new();
        CampaignTests.WriteParty(scratch, Rules.ClassicPath);
        List<string> containers = SampleSet.Select(id => Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch)).ToList();
        List<string> script = File.ReadAllLines(CampaignTests.Script("crypt.script"))
            .Select(line => line.Split('#')[0].Trim())
            .Where(line => line.Length > 0)
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        string fromDirectories = host.Call(engine => PlayAndSave(ModuleLoader.Load(CampaignTests.SampleCrypt, []), scratch, script, engine));
        string fromContainers = host.Call(engine =>
        {
            List<ProductContentBundle> bundles = containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList();
            try
            {
                List<ModuleSource> sources = bundles.Select(bundle => (ModuleSource)new BundleModuleSource(bundle)).ToList();
                ModuleSet set = ModuleLoader.Load(sources[^1], sources, containers, "Pack it.");
                Assert.Empty(set.Diagnostics);
                return PlayAndSave(set, scratch, script, engine);
            }
            finally
            {
                bundles.ForEach(bundle => bundle.Dispose());
            }
        });

        // Same moves and rolls: the saves are identical, except that only a packed module records its identity.
        Assert.DoesNotContain("\"identity\"", fromDirectories, StringComparison.Ordinal);
        Assert.Contains("\"identity\"", fromContainers, StringComparison.Ordinal);
        Assert.Equal(fromDirectories, KeptContent.WithoutIdentities(fromContainers));
        Assert.Contains("\"ended\": true", fromContainers, StringComparison.Ordinal);
    }

    [Fact]
    public void PackedModulesInstallSeparatelyAndPlayLikeTheirDirectories()
    {
        using TempModules scratch = new();
        CampaignTests.WriteParty(scratch, Rules.ClassicPath);
        string library = Path.Combine(scratch.Root, "library");
        foreach (string id in SampleSet)
        {
            (int code, string printed) = CampaignTests.Run(scratch, "module", "pack", Path.Combine(Rules.RepositoryRoot, "modules", id), "--output", Path.Combine(library, $"{id}-0.1.0.rpak"));
            Assert.True(code == 0, printed);
        }

        string[] play = ["play", "--party", "ada.json,brom.json", "--seed", "4", "--script", CampaignTests.Script("crypt.script"), "--json"];
        (int fromSource, string sourceOutput) = CampaignTests.Run(scratch, [play[0], "--campaign", CampaignTests.SampleCrypt, .. play[1..]]);
        (int fromLibrary, string libraryOutput) = CampaignTests.Run(scratch, [play[0], "--campaign", Path.Combine(library, "sample-crypt-0.1.0.rpak"), .. play[1..]]);
        Assert.Equal(0, fromSource);
        Assert.Equal(0, fromLibrary);
        Assert.Equal(sourceOutput, libraryOutput);

        (int depsCode, string deps) = CampaignTests.Run(scratch, "module", "deps", Path.Combine(library, "sample-crypt-0.1.0.rpak"));
        Assert.Equal(0, depsCode);
        Assert.Contains(Path.Combine("library", "classic-0.1.0.rpak"), deps, StringComparison.Ordinal);
    }

    [Fact]
    public void PackRefusesAnInvalidModule()
    {
        using TempModules scratch = new();
        string broken = scratch.Module("broken", "ruleset");
        scratch.Write("broken/classes/x.json", """{ "type": "spellbook", "id": "x" }""");

        (int code, string printed) = CampaignTests.Run(scratch, "module", "pack", broken);

        Assert.Equal(1, code);
        Assert.Contains("definition.type-unknown", printed, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(scratch.Root, "*.rpak"));
    }

    [Fact]
    public void AnInstalledCopyOfASourceModuleIsTheSameModuleUnlessItDiffers()
    {
        using TempModules scratch = new();
        string classic = scratch.Module("classic", "ruleset");
        string house = scratch.Module("house", "extension", requires: TempModules.Require("classic", "*"));
        Pack(classic, scratch, Path.Combine(scratch.Root, "classic-0.1.0.rpak"));

        Assert.Empty(Load(house).Diagnostics);

        scratch.Write("classic/notes.txt", "Edited after packing.");
        ModuleDiagnostic ambiguous = Assert.Single(Load(house).Diagnostics);
        Assert.Equal("resolve.ambiguous", ambiguous.Rule);
        Assert.Contains("classic-0.1.0.rpak", ambiguous.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABrokenContainerIsNamedWhenItsModuleIsMissing()
    {
        using TempModules scratch = new();
        string house = scratch.Module("house", "extension", requires: TempModules.Require("classic", "*"));
        scratch.Write("classic-0.1.0.rpak", "not a container");

        ModuleDiagnostic missing = Assert.Single(Load(house).Diagnostics);

        Assert.Equal("resolve.not-found", missing.Rule);
        Assert.Contains("classic-0.1.0.rpak", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackRefusesToWriteIntoTheModuleItPacks()
    {
        using TempModules scratch = new();
        string classic = scratch.Module("classic", "ruleset");
        using StringWriter printed = new();

        int code = Cli.TalesCli.Run(["module", "pack", "."], printed, classic);

        Assert.Equal(2, code);
        Assert.Contains("inside the module it packs", printed.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void AnUnreadableLibraryIsAProblemNotACrash()
    {
        using TempModules scratch = new();
        string library = Path.Combine(scratch.Root, "library");
        Directory.CreateDirectory(library);
        File.SetUnixFileMode(library, UnixFileMode.None);
        try
        {
            using EngineTestHost host = EngineTestHost.Create();
            List<string> problems = [];
            List<ProductContentBundle> opened = [];
            host.Call(engine => EngineContainerOpener.OpenAll(engine.Content, library, opened, problems));

            Assert.Empty(opened);
            Assert.Contains("Can't read the directory", Assert.Single(problems), StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(library, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void GameProductContentRootCarriesOnlyProductShadersAndNoBundledModules()
    {
        string csprojPath = Path.Combine(Rules.RepositoryRoot, "src", "RustyTales.Game", "RustyTales.Game.csproj");
        string csproj = File.ReadAllText(csprojPath);
        Assert.Contains("<RustyEngineProductContentRoot>$(MSBuildProjectDirectory)/Content</RustyEngineProductContentRoot>", csproj, StringComparison.Ordinal);
        Assert.DoesNotContain("<RustyEngineContentBundle", csproj, StringComparison.Ordinal);

        string contentRoot = Rules.GameContentRoot;
        Assert.True(Directory.Exists(contentRoot));
        Assert.Empty(Directory.GetDirectories(contentRoot));
        string[] files = Directory.GetFiles(contentRoot)
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray()!;
        Assert.Equal(["foliage_cards.wgsl", "vdtm.wgsl", "vdtm_lit.wgsl", "voxel_tones.wgsl"], files);
    }

    private static ModuleSet Load(string path)
    {
        using EngineTestHost host = EngineTestHost.Create();
        return host.Call(engine => ModuleLoader.Load(path, [], new EngineContainerOpener(engine.Content)));
    }

    private static string PlayAndSave(ModuleSet set, TempModules scratch, List<string> script, IEngineContext engine)
    {
        List<ModuleDiagnostic> problems = [];
        List<Character> party = new[] { "ada.json", "brom.json" }
            .Select(file => CharacterFile.Read(Path.Combine(scratch.Root, file), set, problems)!)
            .ToList();
        Assert.Empty(problems);
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, party, 3);
        CampaignRunner runner = new(set.Rules, state);
        runner.Begin(new EngineRandom(engine.Random));
        foreach (string command in script)
        {
            runner.Execute(command, new EngineRandom(engine.Random));
        }

        return SaveFile.ToJson(state, set);
    }

    /// <summary>Packs a module with <c>tales module pack</c> (the pinned pair's <c>rusty pack-content</c>).</summary>
    internal static string Pack(string directory, TempModules scratch, string? output = null)
    {
        output ??= Path.Combine(scratch.Root, Path.GetFileName(directory) + ".rpak");
        (int code, string printed) = CampaignTests.Run(scratch, "module", "pack", directory, "--output", output);
        Assert.True(code == 0, printed);
        return output;
    }
}
