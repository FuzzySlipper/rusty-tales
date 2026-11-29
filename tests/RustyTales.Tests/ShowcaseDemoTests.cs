using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;

namespace RustyTales.Tests;

/// <summary>
/// Validates and headlessly plays both Phase 2 bundled showcase demos
/// (<c>wizardry-delve</c> first-person crawler and <c>crystal-keep</c> side-view JRPG)
/// from opening scene dialogue through locked doors and boss victory.
/// </summary>
public sealed class ShowcaseDemoTests
{
    [Theory]
    [InlineData("wizardry-rules")]
    [InlineData("wizardry-art")]
    [InlineData("wizardry-delve")]
    [InlineData("jrpg-rules")]
    [InlineData("jrpg-art")]
    [InlineData("crystal-keep")]
    public void ShowcaseModulesLoadAndValidateCleanly(string moduleId)
    {
        string moduleDir = Path.Combine(Rules.RepositoryRoot, "modules", moduleId);
        string modulesRoot = Path.Combine(Rules.RepositoryRoot, "modules");
        ModuleSet set = ModuleLoader.Load(moduleDir, [modulesRoot]);
        Assert.Empty(set.Diagnostics);
    }

    [Fact]
    public void WizardryEnemyPuppetsLoadInTheEngineWithEveryClipTheirSheetsPlay()
    {
        string modulesRoot = Path.Combine(Rules.RepositoryRoot, "modules");
        ModuleSet set = ModuleLoader.Load(Path.Combine(modulesRoot, "wizardry-delve"), [modulesRoot]);
        Assert.Empty(set.Diagnostics);
        List<Definition> enemies = set.Rules!.OfType(DefinitionTypes.Figure)
            .Where(figure => figure.Json.TryGetProperty("monster", out _))
            .Select(figure => set.Rules.Reference(figure, "$.sprite"))
            .ToList();
        Assert.Equal(4, enemies.Count);

        using EngineTestHost host = EngineTestHost.Create();
        foreach (Definition sheet in enemies)
        {
            Assert.True(sheet.Json.TryGetProperty("puppet", out JsonElement puppet), $"{sheet.QualifiedId} has no puppet");
            byte[] clm = File.ReadAllBytes(Path.Combine(modulesRoot, sheet.Module, puppet.GetString()!));
            (HashSet<string> clips, System.Numerics.Vector4 bounds) = host.Call(engine =>
            {
                PuppetResourceInfo made = engine.Puppets.CreatePuppetResource(new PuppetResourceCreateRequest(clm));
                HashSet<string> names = engine.Puppets.ReadPuppetClips(made.Resource).ToArray().Select(clip => clip.Name).ToHashSet();
                made.Resource.Dispose();
                return (names, made.Bounds);
            });

            Assert.True(bounds.Z > 0 && bounds.W > 0, $"{sheet.QualifiedId} draws nothing");
            foreach (JsonProperty animation in sheet.Json.GetProperty("animations").EnumerateObject())
            {
                string clip = animation.Value.TryGetProperty("clip", out JsonElement named) ? named.GetString()! : animation.Name;
                Assert.True(clips.Contains(clip), $"{sheet.QualifiedId} animation '{animation.Name}' plays clip '{clip}', which its puppet lacks ({string.Join(", ", clips)})");
            }
        }
    }

    [Theory]
    [InlineData("wizardry-delve", "The Dread Knight collapses", "Gate Warden:")]
    [InlineData("crystal-keep", "the Crimson Drake yields", "Keep Archivist:")]
    public void ShowcaseCampaignsPlayThroughDialogueShrineLockedDoorAndBossToVictory(string campaignId, string expectedEnding, string expectedSpeaker)
    {
        using TempModules scratch = new();
        string scriptPath = Path.Combine(scratch.Root, $"{campaignId}-smoke.txt");
        File.WriteAllText(scriptPath, """
            right
            forward
            around
            forward
            right
            forward
            choose 1
            choose 2
            buy 1
            leave
            choose 3
            choose 4
            forward
            right
            forward
            forward
            open east
            forward
            """);

        string campaignDir = Path.Combine(Rules.RepositoryRoot, "modules", campaignId);
        string modulesRoot = Path.Combine(Rules.RepositoryRoot, "modules");
        using StringWriter output = new();
        int code = TalesCli.Run(
            [
                "play",
                "--campaign", campaignDir,
                "--modules", modulesRoot,
                "--script", scriptPath,
                "--seed", "7",
                "--fail-on-refusal",
                "--json",
            ],
            output,
            Rules.RepositoryRoot);

        string json = output.ToString();
        Assert.True(code == TalesCli.Ok, json);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
        Assert.True(doc.RootElement.GetProperty("ended").GetBoolean(), json);
        Assert.Contains(expectedSpeaker, json, StringComparison.Ordinal);
        Assert.Contains(expectedEnding, json, StringComparison.Ordinal);
    }
}
