using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Game;

namespace RustyTales.Tests;

/// <summary>
/// A stepped clock: the crawler fixture with its campaign clock in <c>"stepped"</c> mode, where
/// each of the party's commands runs the clock until the party's actors are free again, and the
/// catacomb's rat pack stands on a board (<c>tactics-catacomb-stepped.script</c>).
/// </summary>
public sealed class TacticsSteppedTests
{
    private static string Script => CampaignTests.Script("tactics-catacomb-stepped.script");

    /// <summary>The repository's modules, for the art the crawler requires (the copy is outside the repository's workspace).</summary>
    private static string Modules => Path.Combine(Rules.RepositoryRoot, "modules");

    /// <summary>A copy of the tactics fixtures with the crawler's clock stepped and the rats on the brigand wedge.</summary>
    private static string SteppedFixtures(TempModules scratch)
    {
        string root = Path.Combine(scratch.Root, "fixtures");
        foreach (string file in Directory.GetFiles(TacticsMovementTests.Fixtures, "*", SearchOption.AllDirectories))
        {
            string to = Path.Combine(root, Path.GetRelativePath(TacticsMovementTests.Fixtures, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }

        Replace(Path.Combine(root, "tactics-crawler", "campaign.json"), "\"clock\": { \"mode\": \"real_time\", \"step_ms\": 20 }", "\"clock\": { \"mode\": \"stepped\", \"step_ms\": 20 }");
        Replace(Path.Combine(root, "tactics-crawler", "catacomb.json"), "\"behavior\": \"tactics-rules:swarm\" }", "\"behavior\": \"tactics-rules:swarm\", \"formation\": \"tactics-rules:brigand_wedge\" }");
        return root;
    }

    private static void Replace(string path, string from, string to)
    {
        string text = File.ReadAllText(path);
        Assert.Contains(from, text, StringComparison.Ordinal);
        File.WriteAllText(path, text.Replace(from, to, StringComparison.Ordinal));
    }

    [Fact]
    public void EachCrewCommandRunsTheClockUntilTheCrewIsFreeAndTheRatsFallOnTheirBoard()
    {
        using TempModules scratch = new();
        string fixtures = SteppedFixtures(scratch);
        string transcript = CliTranscript.Run(scratch.Root,
            ["play", "--campaign", Path.Combine(fixtures, "tactics-crawler"), "--modules", fixtures, "--modules", Modules, "--seed", "1", "--script", Script]);
        Assert.Contains("Ghoul is defeated at [4, 0]", transcript, StringComparison.Ordinal);
        Assert.Contains("Rat pack is defeated", transcript, StringComparison.Ordinal);
        Assert.DoesNotContain("Can't", transcript, StringComparison.Ordinal);
        Golden.Verify("tactics-catacomb-stepped-play.txt", transcript);
    }

    [Fact]
    public void TheGamesFramesPassNoTimeInASteppedAreaAndACommandRunsTheClock()
    {
        using TempModules scratch = new();
        RealTimeClockTests.WriteFixture(scratch.Root, campaignExtra: """ "clock": { "mode": "stepped" } """, archer: true);
        List<string> containers = new[] { "phased-rules", "phased-art", "phased-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            session.Refresh();
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = Assert.Single(session.Campaigns).Bundle, seed = "42" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            // A second of frames: the stepped area's clock doesn't run on its own.
            Assert.False(session.RunsRealTime);
            for (int frame = 0; frame < 60; frame++)
            {
                Assert.False(session.AdvanceClock(engine, 1, 1.0 / 60.0));
            }

            Assert.Equal(0, session.Runner!.Step);

            // Dax's arrow runs the clock until Dax is free again: windup, effect and recovery, 750 ms.
            session.Execute(engine, "act loose Dax");
            Assert.Equal(38, session.Runner.Step);
            Assert.Contains(session.Log, line => line.Contains("Dax finishes Loose at 750 ms", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void AStepSavedMidFightResumesExactly()
    {
        using TempModules scratch = new();
        string fixtures = SteppedFixtures(scratch);
        string campaign = Path.Combine(fixtures, "tactics-crawler");
        string[] lines = File.ReadAllLines(Script).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        int split = Array.IndexOf(lines, "act spear 1") + 1;
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);
        File.WriteAllLines(Path.Combine(scratch.Root, "whole.script"), lines);

        string whole = CliTranscript.Run(scratch.Root, ["play", "--campaign", campaign, "--modules", fixtures, "--modules", Modules, "--seed", "1", "--script", "whole.script"]);
        CliTranscript.Run(scratch.Root, ["play", "--campaign", campaign, "--modules", fixtures, "--modules", Modules, "--seed", "1", "--script", "first.script", "--save", "mid.json"]);
        string resumed = CliTranscript.Run(scratch.Root, ["play", "--campaign", campaign, "--modules", fixtures, "--modules", Modules, "--load", "mid.json", "--script", "second.script"]);
        // What follows the split plays the same from the save as in one unbroken run.
        string tail = whole[whole.LastIndexOf("> act spear 2", StringComparison.Ordinal)..whole.LastIndexOf("[exit", StringComparison.Ordinal)];
        Assert.Contains("Rat pack is defeated", tail, StringComparison.Ordinal);
        Assert.Contains(tail, resumed, StringComparison.Ordinal);
    }
}
