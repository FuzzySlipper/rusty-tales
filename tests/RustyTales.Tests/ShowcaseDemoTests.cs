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
    [OptionalSiblingRepoTheory("tales-shorts", "modules/wizardry-delve/module.json")]
    [InlineData("wizardry-rules")]
    [InlineData("wizardry-art")]
    [InlineData("wizardry-delve")]
    [InlineData("jrpg-rules")]
    [InlineData("jrpg-art")]
    [InlineData("crystal-keep")]
    public void ShowcaseModulesLoadAndValidateCleanly(string moduleId)
    {
        string modulesRoot = Rules.TalesShortsModulesRoot;
        string moduleDir = Path.Combine(modulesRoot, moduleId);
        ModuleSet set = ModuleLoader.Load(moduleDir, [modulesRoot]);
        Assert.Empty(set.Diagnostics);
    }

    [OptionalSiblingRepoFact("tales-shorts", "modules/wizardry-delve/module.json")]
    public void WizardryEnemyVdtmRigsLoadInTheEngineWithEveryClipTheirSheetsPlay()
    {
        string modulesRoot = Rules.TalesShortsModulesRoot;
        ModuleSet set = ModuleLoader.Load(Path.Combine(modulesRoot, "wizardry-delve"), [modulesRoot]);
        Assert.Empty(set.Diagnostics);
        List<Definition> enemies = set.Rules!.OfType(DefinitionTypes.Figure)
            .Where(figure => figure.Json.TryGetProperty("character", out _))
            .Select(figure => set.Rules.Reference(figure, "$.sprite"))
            .ToList();
        Assert.Equal(5, enemies.Count);

        using EngineTestHost host = EngineTestHost.Create();
        int vdtmCount = 0;
        foreach (Definition sheet in enemies)
        {
            if (!sheet.Json.TryGetProperty("vdtm", out JsonElement vdtm))
            {
                continue;
            }

            vdtmCount++;
            string vdtmPath = Path.Combine(modulesRoot, sheet.Module, vdtm.GetString()!);
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(vdtmPath));
            string meshRel = doc.RootElement.GetProperty("mesh").GetString()!;
            string meshFull = Path.Combine(Path.GetDirectoryName(vdtmPath)!, meshRel);
            byte[] glb = File.ReadAllBytes(meshFull);
            HashSet<string> clips = host.Call(engine =>
            {
                using ContentReference meshRef = engine.Content.AdmitReference(new ContentAdmissionRequest(meshRel, glb, Array.Empty<ContentSourceFile>()));
                using RenderResource mesh = engine.Animation.OpenAnimatedMeshFromContent(new(meshRef));
                return engine.Animation.ReadClips(mesh).ToArray().Select(clip => clip.Id).ToHashSet(StringComparer.Ordinal);
            });

            foreach (JsonProperty animation in sheet.Json.GetProperty("animations").EnumerateObject())
            {
                string clip = animation.Value.TryGetProperty("clip", out JsonElement named) ? named.GetString()! : animation.Name;
                Assert.True(clips.Contains(clip), $"{sheet.QualifiedId} animation '{animation.Name}' plays clip '{clip}', which its VDTM rig lacks ({string.Join(", ", clips)})");
            }
        }

        Assert.True(vdtmCount >= 4, $"Expected at least 4 VDTM enemy rigs in wizardry-delve, found {vdtmCount}");
    }

    [OptionalSiblingRepoTheory("tales-shorts", "modules/wizardry-delve/module.json")]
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

        string modulesRoot = Rules.TalesShortsModulesRoot;
        string campaignDir = Path.Combine(modulesRoot, campaignId);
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
