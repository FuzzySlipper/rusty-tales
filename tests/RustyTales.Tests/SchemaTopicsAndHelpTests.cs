using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// The names <c>tales</c> lists (schema topics, the operations and slices a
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
            Assert.NotEmpty(Ok(modules, "schema", topic));
            using JsonDocument _ = JsonDocument.Parse(Ok(modules, "schema", topic, "--json"));
        }
    }

    [Fact]
    public void ModuleScopedSchemaFiltersOnlyNameRegisteredOperationsQueriesAndSlices()
    {
        DomainRegistry domains = TalesDomains.Default;
        Assert.Empty(ModuleUse.OperationNeeds.Keys.Except(
            domains.ScriptOperations.Select(operation => operation.Shape.Name).Concat(OperationTypes.CampaignSafe.Select(operation => operation.Name))));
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

    private static string Ok(TempModules modules, params string[] args)
    {
        (int code, string output) = CampaignTests.Run(modules, args);
        Assert.True(code == TalesCli.Ok, $"tales {string.Join(' ', args)} returned {code}: {output}");
        return output;
    }
}
