using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// The names <c>tales</c> lists (schema topics, the queries and slices a
/// module-scoped schema filters on, commands and puppet commands) are ones
/// that exist, and commands load installed containers alike.
/// </summary>
public sealed class SchemaTopicsAndHelpTests
{
    [Fact]
    public void EveryListedSchemaTopicPrintsAndIsListedEverywhere()
    {
        using TempModules modules = new();
        string overview = Ok(modules, "schema");
        string usage = Ok(modules, "schema", "--help");
        string help = Ok(modules, "--help");
        string schemaHelp = help[help.IndexOf("\n  schema ", StringComparison.Ordinal)..help.IndexOf("\n  authoring ", StringComparison.Ordinal)];
        HashSet<string> helpWords = schemaHelp.Split([' ', ',', '.', '\n'], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        (int badCode, string bad) = CampaignTests.Run(modules, "schema", "no-such-topic");
        Assert.Equal(TalesCli.Usage, badCode);
        using JsonDocument json = JsonDocument.Parse(Ok(modules, "schema", "--json"));
        List<string> topics = json.RootElement.GetProperty("topics").EnumerateArray().Select(topic => topic.GetString()!).ToList();
        Assert.Contains("scripts", topics);
        Assert.Contains("camera", topics);
        Assert.Contains("style", topics);
        foreach (string topic in topics)
        {
            Assert.Contains($"\n  {topic} ", overview, StringComparison.Ordinal);
            Assert.Contains(topic, usage, StringComparison.Ordinal);
            Assert.Contains(topic, bad, StringComparison.Ordinal);
            Assert.Contains(topic, helpWords);
            Assert.NotEmpty(Ok(modules, "schema", topic));
            using JsonDocument _ = JsonDocument.Parse(Ok(modules, "schema", topic, "--json"));
        }
    }

    [Fact]
    public void ModuleScopedSchemaFiltersOnlyNameRegisteredQueriesAndSlices()
    {
        DomainRegistry domains = TalesDomains.Default;
        Assert.Empty(ModuleUse.QueryNeeds.Keys.Except(domains.ScriptQueries.Select(query => query.Name)));
        Assert.Empty(ModuleUse.SliceNeeds.Keys.Except(domains.Slices.Select(slice => slice.Key)));
    }

    [Fact]
    public void HelpWorksForEveryCommandAndAnywhereInIt()
    {
        using TempModules modules = new();
        string all = Ok(modules, "--help");
        foreach (CommandHelp command in CommandHelp.All)
        {
            Assert.Contains($"\n  {command.Name} ", all, StringComparison.Ordinal);
            string help = Ok(modules, [.. command.Name.Split(' '), "--help"]);
            Assert.StartsWith($"tales {command.Name}: ", help, StringComparison.Ordinal);
            Assert.Contains($"tales {command.Name}", help[help.IndexOf('\n')..], StringComparison.Ordinal);
        }

        Assert.Equal(Ok(modules, "play", "--help"), Ok(modules, "play", "--campaign", "x", "--help"));
        Assert.Equal(Ok(modules, "play", "--help"), Ok(modules, "help", "play"));
        Assert.Contains("module validate", Ok(modules, "module", "--help"), StringComparison.Ordinal);
        Assert.Equal(TalesCli.Usage, CampaignTests.Run(modules, "nonsense", "--help").Code);
    }

    [Fact]
    public void PuppetOrbitCommandsInTheSchemaAreOnesTalesRuns()
    {
        using TempModules modules = new();
        using JsonDocument json = JsonDocument.Parse(Ok(modules, "schema", "puppets", "--json"));
        List<string> listed = json.RootElement.GetProperty("commands").EnumerateArray()
            .Select(command => command.GetString()!)
            .Where(command => command.StartsWith("tales puppet orbit ", StringComparison.Ordinal))
            .Select(command => command.Split(' ')[3])
            .ToList();
        Assert.Contains("vdtm-face", listed);
        Assert.Empty(listed.Except(PuppetCommand.OrbitCommands));
    }

    [Fact]
    public void ArtCommandsLoadInstalledContainersAndReportAModuleThatDoesNot()
    {
        using TempModules modules = new();
        string shared = modules.Module("shared-art", "assets");
        string hero = modules.Module("hero-art", "assets", requires: TempModules.Require("shared-art", "*"));
        Ok(modules, "style", "init", hero);
        EngineContentTests.Pack(shared, modules);
        Directory.Delete(shared, recursive: true);

        Ok(modules, "attachment", "list", hero, "--modules", modules.Root);
        Ok(modules, "style", "validate", hero, "--modules", modules.Root);
        (int syncCode, string sync) = CampaignTests.Run(modules, "portrait", "sync", hero, "--asset", "nobody", "--out", "x.png", "--modules", modules.Root);
        Assert.NotEqual(TalesCli.Ok, syncCode);
        Assert.DoesNotContain("Could not load module", sync, StringComparison.Ordinal);

        string empty = Path.Combine(modules.Root, "empty");
        Directory.CreateDirectory(empty);
        (int styleCode, string style) = CampaignTests.Run(modules, "style", "validate", hero, "--modules", empty);
        Assert.Equal(TalesCli.Invalid, styleCode);
        Assert.Contains("shared-art", style, StringComparison.Ordinal);
    }

    /// <summary>The owner's PNG is read from its container, whether the packed module is a dependency or the root.</summary>
    [Fact]
    public void PortraitSyncCropsASheetFromAnInstalledContainer()
    {
        using TempModules modules = new();
        string shared = modules.Module("shared-art", "assets");
        string hero = modules.Module("hero-art", "assets", requires: TempModules.Require("shared-art", "*"));
        modules.Write("shared-art/art.json", """
            [{ "type": "asset", "id": "knight", "media": "sheet", "file": "knight.png", "frame_size": [16, 32] }]
            """);
        PngRgba sheet = new(32, 32);
        for (int pixel = 0; pixel < 32 * 32; pixel++)
        {
            // The first frame is red, the second green.
            sheet.Pixels[(pixel * 4) + (pixel % 32 < 16 ? 0 : 1)] = 200;
            sheet.Pixels[(pixel * 4) + 3] = 255;
        }

        sheet.Save(Path.Combine(shared, "knight.png"));
        string[] options = ["--asset", "shared-art:knight", "--frame", "1", "--size", "24", "--modules", modules.Root];
        string loose = Path.Combine(modules.Root, "loose.png");
        Ok(modules, ["portrait", "sync", hero, "--out", loose, .. options]);

        string packed = EngineContentTests.Pack(shared, modules);
        Directory.Delete(shared, recursive: true);
        string dependency = Path.Combine(modules.Root, "dependency.png");
        Ok(modules, ["portrait", "sync", hero, "--out", dependency, .. options]);
        string root = Path.Combine(modules.Root, "root.png");
        Ok(modules, ["portrait", "sync", packed, "--out", root, .. options]);

        PngRgba portrait = PngRgba.Load(dependency);
        Assert.Equal((24, 24), (portrait.Width, portrait.Height));
        int middle = ((12 * 24) + 12) * 4;
        Assert.True(portrait.Pixels[middle + 1] > 150 && portrait.Pixels[middle] < 50, "The portrait is of the second, green frame.");
        Assert.Equal(PngRgba.Load(loose).Pixels, portrait.Pixels);
        Assert.Equal(portrait.Pixels, PngRgba.Load(root).Pixels);
    }

    /// <summary>One requirement beside the module, one in the directory <c>--modules</c> gives: both are searched, as before the shared loader.</summary>
    [Fact]
    public void AttachmentAndPortraitCommandsSearchBesideTheModuleAndInTheGivenDirectories()
    {
        using TempModules modules = new();
        string shared = modules.Module("far-art", "assets", directory: "shared/far-art");
        string near = modules.Module("near-art", "assets", directory: "local/near-art");
        string root = modules.Module("root-art", "assets", requires: $"{TempModules.Require("far-art", "*")}, {TempModules.Require("near-art", "*")}", directory: "local/root-art");
        File.WriteAllBytes(Path.Combine(shared, "blade.png"), TestFiles.SolidPng(16, 16, 200, 200, 200));
        File.WriteAllBytes(Path.Combine(near, "knight.png"), TestFiles.SolidPng(32, 32, 40, 200, 40));
        modules.Write("shared/far-art/art.json", """[{ "type": "asset", "id": "blade", "media": "image", "file": "blade.png" }]""");
        modules.Write("local/near-art/art.json", """[{ "type": "asset", "id": "knight", "media": "sheet", "file": "knight.png", "frame_size": [16, 32] }]""");
        modules.Write("local/root-art/art.json", """[{ "type": "attachment", "id": "sword", "socket": "hand_r", "sprite": "far-art:blade" }]""");
        string[] given = ["--modules", Path.Combine(modules.Root, "shared")];

        Assert.Contains("root-art:sword", Ok(modules, ["attachment", "list", root, .. given]), StringComparison.Ordinal);
        Assert.Contains("root-art:sword", Ok(modules, ["attachment", "inspect", root, "sword", .. given]), StringComparison.Ordinal);
        Ok(modules, ["attachment", "nudge", root, "sword", "--scale", "1.5", .. given]);
        Ok(modules, ["portrait", "sync", root, "--asset", "near-art:knight", "--out", Path.Combine(modules.Root, "knight.png"), .. given]);

        // A workspace that lists only the other directory doesn't hide the module's neighbours either.
        modules.Write("tales.json", """{ "modules": ["shared"] }""");
        Assert.Contains("root-art:sword", Ok(modules, ["attachment", "list", root]), StringComparison.Ordinal);
        Ok(modules, ["portrait", "sync", root, "--asset", "near-art:knight", "--out", Path.Combine(modules.Root, "again.png")]);
    }

    private static string Ok(TempModules modules, params string[] args)
    {
        (int code, string output) = CampaignTests.Run(modules, args);
        Assert.True(code == TalesCli.Ok, $"tales {string.Join(' ', args)} returned {code}: {output}");
        return output;
    }
}
