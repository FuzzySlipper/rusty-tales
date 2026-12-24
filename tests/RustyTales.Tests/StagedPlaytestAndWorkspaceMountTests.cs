using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Game;

namespace RustyTales.Tests;

/// <summary>
/// Coverage for Phase 1 staged playtest host + dynamic <c>tales.workspace</c> hot-mounting:
/// - Hot-mounting and switching workspaces in <see cref="TalesDebugModule"/> without restarting the host.
/// - <c>tales playtest status|list|spawn</c> CLI behavior and dead-session record pruning.
/// </summary>
public sealed class StagedPlaytestAndWorkspaceMountTests
{
    [Fact]
    public void TalesDebugModule_WorkspaceHotMount_SwitchesWorkspacesAndCampaignsLive()
    {
        using TempModules scratch = new();
        string wsA = WriteMinimalWorkspace(scratch, "ws-alpha", "alpha");
        string wsB = WriteMinimalWorkspace(scratch, "ws-beta", "beta");

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            WorkspaceModules workspaces = new([]);
            ModuleLibrary library = new(
                problems =>
                {
                    List<ProductContentBundle> bundles = [];
                    workspaces.Open(engine.Content, bundles, problems);
                    return bundles;
                },
                problems => workspaces.Prepare(engine.Content, problems),
                GameComposition.Domains);
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { }, null, workspaces);

            session.Refresh();
            Assert.Empty(session.Campaigns);

            // 1. Mount workspace A -> alpha campaign becomes available and launches into Play.
            DebugCommandResult mountA = debug.Workspace(wsA);
            Assert.True(mountA.Succeeded, mountA.Message);
            JsonObject snapA = JsonNode.Parse(mountA.Message)!.AsObject();
            Assert.Single(snapA["workspaces"]!.AsArray());
            Assert.Contains("alpha-camp", snapA["campaigns"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));

            DebugCommandResult startA = debug.Start("alpha-camp", "1");
            Assert.True(startA.Succeeded, startA.Message);
            Assert.Equal(Screen.Play, session.Screen);
            Assert.Equal("alpha-camp:alpha_camp", session.Campaign!.QualifiedId);

            // 2. Hot-switch to workspace B while in Play -> cleanly exits alpha, mounts beta, launches beta.
            DebugCommandResult mountB = debug.Workspace(wsB);
            Assert.True(mountB.Succeeded, mountB.Message);
            Assert.Equal(Screen.Title, session.Screen);
            JsonObject snapB = JsonNode.Parse(mountB.Message)!.AsObject();
            List<string> campIdsB = snapB["campaigns"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()).ToList();
            Assert.Contains("beta-camp", campIdsB);
            Assert.DoesNotContain("alpha-camp", campIdsB);

            DebugCommandResult startB = debug.Start("beta-camp", "2");
            Assert.True(startB.Succeeded, startB.Message);
            Assert.Equal(Screen.Play, session.Screen);
            Assert.Equal("beta-camp:beta_camp", session.Campaign!.QualifiedId);

            // 3. Reload refreshes cleanly; clear unmounts all workspaces; missing dir fails cleanly.
            DebugCommandResult reloaded = debug.Reload();
            Assert.True(reloaded.Succeeded, reloaded.Message);

            DebugCommandResult cleared = debug.Workspace("clear");
            Assert.True(cleared.Succeeded, cleared.Message);
            Assert.Equal(Screen.Title, session.Screen);
            Assert.Empty(session.Campaigns);

            DebugCommandResult bad = debug.Workspace(Path.Combine(scratch.Root, "does-not-exist"));
            Assert.False(bad.Succeeded);
        });
    }

    [Fact]
    public void TalesDebugModule_BrokenWorkspaceScript_ReportsFailedModuleAndStaleContainer_OnReloadAndStart()
    {
        // #12321: Breaking a module's script and reloading must name the failed module, its reason,
        // and that an older container is being kept/played — both in the command answer and in session.Notes.
        using TempModules scratch = new();
        string wsRoot = WriteMinimalWorkspace(scratch, "ws-broken", "brk");
        string campDir = Path.Combine(wsRoot, "modules", "brk-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts", "out"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "ping.ts"), """
            command("ping", () => { say("pong"); });
            """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "out", "ping.js"), """
            command("ping", () => { say("pong"); });
            """);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "brk-camp",
              "title": "brk Campaign",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "brk-rules", "version": "^0.1.0" },
                { "id": "brk-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/ping.ts"] }
            }
            """);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            WorkspaceModules workspaces = new([]);
            ModuleLibrary library = new(
                problems =>
                {
                    List<ProductContentBundle> bundles = [];
                    workspaces.Open(engine.Content, bundles, problems);
                    return bundles;
                },
                problems => workspaces.Prepare(engine.Content, problems),
                GameComposition.Domains);
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { }, null, workspaces);

            DebugCommandResult mounted = debug.Workspace(wsRoot);
            Assert.True(mounted.Succeeded, mounted.Message);
            JsonObject mountSnap = JsonNode.Parse(mounted.Message)!.AsObject();
            Assert.True(mountSnap["ok"]!.GetValue<bool>());
            Assert.Empty(mountSnap["errors"]!.AsArray());

            // Break the compiled script (or remove it like an unbuilt checkout) and reload -> command fails with per-module reason + stale container notice.
            File.WriteAllText(Path.Combine(campDir, "scripts", "out", "ping.js"), "this is not valid javascript {{{");
            DebugCommandResult reloaded = debug.Reload();
            Assert.False(reloaded.Succeeded);
            JsonObject reloadSnap = JsonNode.Parse(reloaded.Message)!.AsObject();
            Assert.False(reloadSnap["ok"]!.GetValue<bool>());
            string allErrors = string.Join("\n", reloadSnap["errors"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Contains("brk-camp", allErrors, StringComparison.Ordinal);
            Assert.Contains("keeping older container", allErrors, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("brk-camp-0.1.0.rpak", allErrors, StringComparison.Ordinal);
            Assert.Contains(session.Notes, n => n.Contains("brk-camp", StringComparison.Ordinal) && n.Contains("keeping older container", StringComparison.OrdinalIgnoreCase));

            // Starting the campaign still keeps the stale-container warning in session.Notes AND in the start reply!
            DebugCommandResult started = debug.Start("brk-camp", "1");
            Assert.True(started.Succeeded, started.Message);
            Assert.Contains("WARNING (workspace errors)", started.Message, StringComparison.Ordinal);
            Assert.Contains("brk-camp", started.Message, StringComparison.Ordinal);
            Assert.Contains("keeping older container", started.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(session.Notes, n => n.Contains("brk-camp", StringComparison.Ordinal) && n.Contains("keeping older container", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void WorkspacePacking_Regressions_PrefixBoundary_CopiedWorkspaceFallback_AndNoFalseStaleWarning()
    {
        // R12321-1: modules/foo-art listed before modules/foo with distinct script errors must attribute each error to its own module.
        using TempModules scratch = new();
        string wsRoot = Path.Combine(scratch.Root, "ws-prefix");
        string fooArtDir = Path.Combine(wsRoot, "modules", "foo-art");
        string fooDir = Path.Combine(wsRoot, "modules", "foo");
        Directory.CreateDirectory(Path.Combine(fooArtDir, "scripts", "out"));
        Directory.CreateDirectory(Path.Combine(fooDir, "scripts", "out"));
        File.WriteAllText(Path.Combine(wsRoot, "tales.json"), """
            {
              "modules": ["modules"],
              "authoring": { "modules": ["modules/foo-art", "modules/foo"], "staging": ".tales/staged", "exports": "exports" }
            }
            """);
        File.WriteAllText(Path.Combine(fooArtDir, "module.json"), """
            { "format": 1, "id": "foo-art", "title": "Foo Art", "kind": "assets", "version": "0.1.0", "provenance": "Test.", "requires": [], "scripts": { "files": ["scripts/art.ts"] } }
            """);
        File.WriteAllText(Path.Combine(fooArtDir, "scripts", "art.ts"), "export {};");
        File.WriteAllText(Path.Combine(fooArtDir, "scripts", "out", "art.js"), "art_broken_token ???");
        File.WriteAllText(Path.Combine(fooDir, "module.json"), """
            { "format": 1, "id": "foo", "title": "Foo", "kind": "assets", "version": "0.1.0", "provenance": "Test.", "requires": [], "scripts": { "files": ["scripts/main.ts"] } }
            """);
        File.WriteAllText(Path.Combine(fooDir, "scripts", "main.ts"), "export {};");
        File.WriteAllText(Path.Combine(fooDir, "scripts", "out", "main.js"), "foo_broken_token ???");

        RustyTales.Kernel.Modules.Workspace prefixWs = RustyTales.Kernel.Modules.Workspace.Find(wsRoot, [])!;
        List<string> prefixProblems = [];
        RustyTales.Core.Authoring.WorkspacePacking.Prepare(
            prefixWs,
            new NoContainers(),
            GameComposition.Domains,
            (_, target) => File.WriteAllText(target, "PACKED"),
            "build-1",
            prefixProblems);
        string fooArtLine = Assert.Single(prefixProblems, p => p.StartsWith("Module 'foo-art' failed to pack", StringComparison.Ordinal));
        string fooLine = Assert.Single(prefixProblems, p => p.StartsWith("Module 'foo' failed to pack", StringComparison.Ordinal));
        Assert.Contains("art.js", fooArtLine, StringComparison.Ordinal);
        Assert.DoesNotContain("main.js", fooArtLine, StringComparison.Ordinal);
        Assert.Contains("main.js", fooLine, StringComparison.Ordinal);
        Assert.DoesNotContain("art.js", fooLine, StringComparison.Ordinal);

        // R12321-2: Copied workspace (including .tales/game) at a new path whose compiled script is removed must still
        // detect, preserve, and report the copied fallback .rpak container (instead of claiming "no previous container").
        string origWs = WriteMinimalWorkspace(scratch, "ws-orig", "cp");
        string origCamp = Path.Combine(origWs, "modules", "cp-camp");
        Directory.CreateDirectory(Path.Combine(origCamp, "scripts", "out"));
        File.WriteAllText(Path.Combine(origCamp, "scripts", "hello.ts"), """command("hi", () => { say("hi"); });""");
        File.WriteAllText(Path.Combine(origCamp, "scripts", "out", "hello.js"), """command("hi", () => { say("hi"); });""");
        File.WriteAllText(Path.Combine(origCamp, "module.json"), """
            {
              "format": 1, "id": "cp-camp", "title": "cp Campaign", "kind": "campaign", "version": "0.1.0", "provenance": "Test.",
              "requires": [{ "id": "cp-rules", "version": "^0.1.0" }, { "id": "cp-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/hello.ts"] }
            }
            """);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            WorkspaceModules workspaces = new([]);
            ModuleLibrary library = new(
                problems => { List<ProductContentBundle> b = []; workspaces.Open(engine.Content, b, problems); return b; },
                problems => workspaces.Prepare(engine.Content, problems),
                GameComposition.Domains);
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { }, null, workspaces);

            Assert.True(debug.Workspace(origWs).Succeeded);

            // Copy the whole workspace (including .tales/game) to a new directory and delete scripts/out/hello.js.
            string copiedWs = Path.Combine(scratch.Root, "ws-copied");
            CopyDirectory(origWs, copiedWs);
            File.Delete(Path.Combine(copiedWs, "modules", "cp-camp", "scripts", "out", "hello.js"));

            DebugCommandResult mountCopied = debug.Workspace(copiedWs);
            Assert.False(mountCopied.Succeeded);
            Assert.Contains("cp-camp", mountCopied.Message, StringComparison.Ordinal);
            Assert.Contains("keeping older container", mountCopied.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cp-camp-0.1.0.rpak", mountCopied.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(copiedWs, ".tales", "game", "cp-camp-0.1.0.rpak")));

            // R12321-3: Fresh workspace with valid campaign + unrelated broken module (no prior pack) must NOT claim stale containers are active.
            string mixedWs = WriteMinimalWorkspace(scratch, "ws-mixed", "mix");
            string brokenMod = Path.Combine(mixedWs, "modules", "mix-extra");
            Directory.CreateDirectory(Path.Combine(brokenMod, "scripts"));
            File.WriteAllText(Path.Combine(brokenMod, "module.json"), """
                { "format": 1, "id": "mix-extra", "title": "Broken Extra", "kind": "assets", "version": "0.1.0", "provenance": "Test.", "requires": [], "scripts": { "files": ["scripts/missing.ts"] } }
                """);
            File.WriteAllText(Path.Combine(brokenMod, "scripts", "missing.ts"), "export {};");
            File.WriteAllText(Path.Combine(mixedWs, "tales.json"), """
                {
                  "modules": ["modules"],
                  "authoring": {
                    "modules": ["modules/mix-art", "modules/mix-rules", "modules/mix-camp", "modules/mix-extra"],
                    "staging": ".tales/staged", "exports": "exports"
                  }
                }
                """);

            DebugCommandResult mountMixed = debug.Workspace(mixedWs);
            Assert.False(mountMixed.Succeeded);
            DebugCommandResult startMixed = debug.Start("mix-camp", "1");
            Assert.True(startMixed.Succeeded, startMixed.Message);
            Assert.Contains("WARNING (workspace errors)", startMixed.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("stale workspace container", startMixed.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("no previous container is available", startMixed.Message, StringComparison.Ordinal);
        });
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }

    [Fact]
    public void WorkspacePacking_ThrowingPackCallback_PreservesExistingContainerAtomically()
    {
        // #12321: If packing fails partway through, the previous good .rpak must remain intact and an explicit error must be emitted.
        using TempModules scratch = new();
        string wsRoot = WriteMinimalWorkspace(scratch, "ws-atomic", "atm");
        RustyTales.Kernel.Modules.Workspace ws = RustyTales.Kernel.Modules.Workspace.Find(wsRoot, [])!;
        string packedDir = RustyTales.Core.Authoring.WorkspacePacking.GameDirectory(ws.RootDirectory);

        List<string> firstProblems = [];
        RustyTales.Core.Authoring.WorkspacePacking.Prepare(
            ws,
            new NoContainers(),
            GameComposition.Domains,
            (_, target) => File.WriteAllText(target, "GOOD-RPAK-V1"),
            "build-1",
            firstProblems);
        Assert.Empty(firstProblems);
        string campRpak = Path.Combine(packedDir, "atm-camp-0.1.0.rpak");
        Assert.Equal("GOOD-RPAK-V1", File.ReadAllText(campRpak));

        // Modify campaign.json and simulate a pack failure on atm-camp.
        string campJsonPath = Path.Combine(wsRoot, "modules", "atm-camp", "campaign.json");
        File.WriteAllText(campJsonPath, File.ReadAllText(campJsonPath) + "\n");

        List<string> secondProblems = [];
        RustyTales.Core.Authoring.WorkspacePacking.Prepare(
            ws,
            new NoContainers(),
            GameComposition.Domains,
            (staged, target) =>
            {
                if (staged.EndsWith("atm-camp", StringComparison.Ordinal))
                {
                    throw new IOException("disk full simulated");
                }

                File.WriteAllText(target, "GOOD-RPAK-V2");
            },
            "build-1",
            secondProblems);

        Assert.Equal("GOOD-RPAK-V1", File.ReadAllText(campRpak));
        Assert.Contains(secondProblems, p => p.Contains("atm-camp", StringComparison.Ordinal)
            && p.Contains("disk full simulated", StringComparison.Ordinal)
            && p.Contains("keeping older container", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class NoContainers : RustyTales.Kernel.Modules.IModuleContainerOpener
    {
        public RustyTales.Kernel.Modules.OpenedModuleContainer Open(string path) => throw new IOException($"{path}: no containers in this test.");
    }

    [Fact]
    public void PlaytestCli_StatusListAndDeadRecordPruning_WorkCleanly()
    {
        using TempModules scratch = new();
        string stageDir = Path.Combine(scratch.Root, "staged");
        string sessionsDir = Path.Combine(scratch.Root, "sessions");
        Directory.CreateDirectory(sessionsDir);

        // Write a stale record with an impossible dead PID -> list must prune it automatically.
        string stalePath = Path.Combine(sessionsDir, "stale-run.json");
        File.WriteAllText(stalePath, """
            {
              "Id": "staged:stale-run",
              "Instance": "stale-run",
              "Label": "staged:stale-run",
              "Pid": 99999999,
              "Port": 45555,
              "Url": "http://127.0.0.1:45555",
              "StageDir": "/tmp/none",
              "Workspaces": [],
              "PersistenceRoot": "/tmp/none",
              "LogPath": "/tmp/none/host.log",
              "StartedAtUtc": "2026-01-01T00:00:00Z"
            }
            """);

        string? prevStage = Environment.GetEnvironmentVariable("TALES_PLAYTEST_STAGE");
        string? prevSessions = Environment.GetEnvironmentVariable("TALES_PLAYTEST_SESSIONS");
        try
        {
            Environment.SetEnvironmentVariable("TALES_PLAYTEST_STAGE", stageDir);
            Environment.SetEnvironmentVariable("TALES_PLAYTEST_SESSIONS", sessionsDir);

            // status reports staged=false when not yet staged.
            StringWriter statusOut = new();
            int statusExit = TalesCli.Run(["playtest", "status", "--json"], statusOut, scratch.Root);
            Assert.Equal(0, statusExit);
            JsonObject statusJson = JsonNode.Parse(statusOut.ToString())!.AsObject();
            Assert.False(statusJson["staged"]!.GetValue<bool>());
            Assert.Equal(0, statusJson["activeSessions"]!.GetValue<int>());
            Assert.False(File.Exists(stalePath));

            // spawn without a staged product returns a clear actionable error.
            StringWriter spawnOut = new();
            int spawnExit = TalesCli.Run(["playtest", "spawn", "--instance", "eval-1", "--json"], spawnOut, scratch.Root);
            Assert.Equal(1, spawnExit);
            JsonObject spawnJson = JsonNode.Parse(spawnOut.ToString())!.AsObject();
            Assert.False(spawnJson["ok"]!.GetValue<bool>());
            Assert.Contains("tales playtest stage", spawnJson["error"]!.GetValue<string>(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TALES_PLAYTEST_STAGE", prevStage);
            Environment.SetEnvironmentVariable("TALES_PLAYTEST_SESSIONS", prevSessions);
        }
    }

    private static string WriteMinimalWorkspace(TempModules scratch, string folder, string prefix)
    {
        string wsRoot = Path.Combine(scratch.Root, folder);
        string artDir = Path.Combine(wsRoot, "modules", $"{prefix}-art");
        string rulesDir = Path.Combine(wsRoot, "modules", $"{prefix}-rules");
        string campDir = Path.Combine(wsRoot, "modules", $"{prefix}-camp");
        Directory.CreateDirectory(artDir);
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(campDir);

        File.WriteAllText(Path.Combine(wsRoot, "tales.json"), $$"""
            {
              "modules": ["modules"],
              "authoring": {
                "modules": [
                  "modules/{{prefix}}-art",
                  "modules/{{prefix}}-rules",
                  "modules/{{prefix}}-camp"
                ],
                "staging": ".tales/staged",
                "exports": "exports"
              }
            }
            """);

        File.WriteAllText(Path.Combine(artDir, "module.json"), $$"""
            {
              "format": 1,
              "id": "{{prefix}}-art",
              "title": "{{prefix}} Art",
              "kind": "assets",
              "version": "0.1.0",
              "provenance": "Test fixture.",
              "requires": []
            }
            """);

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), $$"""
            {
              "format": 1,
              "id": "{{prefix}}-rules",
              "title": "{{prefix}} Rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "provenance": "Test fixture.",
              "requires": []
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "ruleset.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "12" }] },
              {
                "type": "action",
                "id": "hit",
                "name": "Hit",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "3" }]
              },
              {
                "type": "combat",
                "id": "fight",
                "name": "Fight",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.str",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0",
                "dead": "never"
              }
            ]
            """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), $$"""
            {
              "format": 1,
              "id": "{{prefix}}-camp",
              "title": "{{prefix}} Campaign",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "{{prefix}}-rules", "version": "^0.1.0" },
                { "id": "{{prefix}}-art", "version": "^0.1.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              {
                "type": "character",
                "id": "hero",
                "name": "{{prefix}} Hero",
                "vitals": { "tracks": { "hp": { "current": 12, "max": 12 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "{{prefix}}-rules:standard",
                  "levels": [{ "class": "{{prefix}}-rules:scout", "gain": 12 }],
                  "experience": 0
                },
                "belongings": { "balances": { "gold": 0 } }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "{{prefix}} Hall",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "{{prefix}}_camp",
                "name": "{{prefix}} Camp",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        return wsRoot;
    }
}
