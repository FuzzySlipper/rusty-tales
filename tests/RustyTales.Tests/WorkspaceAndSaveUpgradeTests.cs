using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Authoring;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Kernel.Modules;
using Xunit;

namespace RustyTales.Tests;

/// <summary>Focused regressions for #11607: WorkspaceModules subdirectory/duplicate handling and save-upgrade dependency resolution.</summary>
public sealed class WorkspaceAndSaveUpgradeTests
{
    [Fact]
    public void WorkspaceModules_ResolvesSubdirectoryRootConsistentlyBetweenPrepareAndOpen_AndHandlesDuplicateModulePaths()
    {
        using TempModules scratch = new();
        string workspaceRoot = Path.Combine(scratch.Root, "my-workspace");
        List<ModuleDiagnostic> diag = [];
        Workspace workspace = WorkspaceScaffold.Create(workspaceRoot, diag)!;
        Assert.Empty(diag);

        string rulesDir = Path.Combine(workspaceRoot, "modules", "mini-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "mini-rules",
          "kind": "ruleset",
          "version": "0.1.0",
          "title": "Mini Rules",
          "requires": [],
          "provenance": "Test fixture."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
        [
          { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 20, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
          { "type": "character-creation", "id": "std", "name": "Standard", "default": true, "attributes": ["might"], "attribute_roll": "3d6", "assignment": "in-order" },
          { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] }
        ]
        """);
        File.WriteAllText(workspace.ManifestPath, """
        {
          "modules": ["modules"],
          "authoring": {
            "modules": ["modules/mini-rules"],
            "staging": ".tales/staged",
            "exports": "exports"
          }
        }
        """);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // Point WorkspaceModules at a subdirectory inside the workspace (e.g. modules/mini-rules):
            // Prepare walks up to workspaceRoot, and Open must find the exact same .tales/game directory.
            WorkspaceModules sub = new([rulesDir]);
            List<string> problems = [];
            sub.Prepare(engine.Content, problems);
            Assert.Empty(problems);

            List<ProductContentBundle> bundles = [];
            sub.Open(engine.Content, bundles, problems);
            Assert.Empty(problems);
            Assert.Single(bundles);
            foreach (ProductContentBundle bundle in bundles)
            {
                bundle.Dispose();
            }

            // Duplicate authored module paths in tales.json must report a build problem cleanly instead of throwing ArgumentException.
            File.WriteAllText(workspace.ManifestPath, """
            {
              "modules": ["modules"],
              "authoring": {
                "modules": ["modules/mini-rules", "./modules/mini-rules"],
                "staging": ".tales/staged",
                "exports": "exports"
              }
            }
            """);
            List<string> dupProblems = [];
            sub.Prepare(engine.Content, dupProblems);
            Assert.NotEmpty(dupProblems);
        });
    }

    [Fact]
    public void ModuleLoader_UpgradesIncompatibleDependencyOnCampaignUpgrade_WhileKeepingCompatibleSavedVersionsPinned()
    {
        using TempModules scratch = new();

        // Install rules 0.1.0 and 0.2.0, art 0.1.0 and 0.1.5, and upgraded campaign 0.2.0 requiring rules ^0.2.0 and art ^0.1.0.
        WriteRuleset(scratch, "rules-0.1.0", "myrules", "0.1.0");
        WriteRuleset(scratch, "rules-0.2.0", "myrules", "0.2.0");
        WriteAssets(scratch, "art-0.1.0", "myart", "0.1.0");
        WriteAssets(scratch, "art-0.1.5", "myart", "0.1.5");

        string campDir = Path.Combine(scratch.Root, "camp-0.2.0");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "mycamp",
          "kind": "campaign",
          "version": "0.2.0",
          "title": "My Camp",
          "requires": [
            { "id": "myrules", "version": "^0.2.0" },
            { "id": "myart", "version": "^0.1.0" }
          ],
          "provenance": "Test fixture."
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
        [
          { "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } },
          { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } } }
        ]
        """);

        // Save was made under mycamp 0.1.0 + myrules 0.1.0 + myart 0.1.0; mycamp 0.1.0 was removed and replaced by 0.2.0.
        List<SavedModule> saved =
        [
            new("mycamp", "0.1.0", null),
            new("myrules", "0.1.0", null),
            new("myart", "0.1.0", null),
        ];

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], saved: saved);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));

        // myrules MUST upgrade to 0.2.0 (not conflict against old saved 0.1.0), while myart stays pinned at compatible saved 0.1.0 instead of jumping to 0.1.5.
        Assert.Equal("0.2.0", set.LoadOrder.Single(m => m.Manifest.Id == "mycamp").Manifest.Version.ToString());
        Assert.Equal("0.2.0", set.LoadOrder.Single(m => m.Manifest.Id == "myrules").Manifest.Version.ToString());
        Assert.Equal("0.1.0", set.LoadOrder.Single(m => m.Manifest.Id == "myart").Manifest.Version.ToString());

        (List<SavedModule> unmatched, List<ModuleManifest> extra) = ModuleLoader.Differences(set, saved);
        Assert.Empty(extra);
        Assert.Equal(["mycamp", "myrules"], unmatched.Select(u => u.Id).Order(StringComparer.Ordinal).ToArray());
    }

    private static void WriteRuleset(TempModules scratch, string folder, string id, string version)
    {
        string dir = Path.Combine(scratch.Root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), $$"""
        {
          "format": 1,
          "id": "{{id}}",
          "kind": "ruleset",
          "version": "{{version}}",
          "title": "{{id}}",
          "requires": [],
          "provenance": "Test fixture."
        }
        """);
        File.WriteAllText(Path.Combine(dir, "rules.json"), """
        [
          { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 20, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
          { "type": "character-creation", "id": "std", "name": "Standard", "default": true, "attributes": ["might"], "attribute_roll": "3d6", "assignment": "in-order" },
          { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] }
        ]
        """);
    }

    private static void WriteAssets(TempModules scratch, string folder, string id, string version)
    {
        string dir = Path.Combine(scratch.Root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), $$"""
        {
          "format": 1,
          "id": "{{id}}",
          "kind": "assets",
          "version": "{{version}}",
          "title": "{{id}}",
          "requires": [],
          "provenance": "Test fixture."
        }
        """);
    }
}
