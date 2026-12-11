using RustyTales.Cli;
using RustyTales.Core.Domains;
using RustyTales.Tests.Beacons;

namespace RustyTales.Tests;

/// <summary>
/// Native domains and scripts acting on the game (Den 11590), in the crawler's catacomb: the
/// tactics-orders fixture script and its twin, the <see cref="GraveOrders"/> C# domain (compiled
/// against the Sdk only, under the native lint), each run an operations definition on a
/// creature (damage and a timed condition), run an event and start timed actions, through the
/// script operations and <c>DomainContext</c>; and <c>act &lt;action&gt; all</c> starts an
/// action for every actor the player orders, reporting each it skips.
/// </summary>
public sealed class TacticsActsTests
{
    [Fact]
    public void TheOrdersScriptChillsTheFellerRaisesTheDirgeAndLoosesJavelinsAndASaveMidChillResumesExactly()
    {
        using TempModules scratch = new();
        CampaignTests.Copy(TacticsMovementTests.Fixtures, scratch.Root);
        string chill = CampaignTests.Script("tactics-orders.script");
        string after = CampaignTests.Script("tactics-orders-after.script");
        File.WriteAllText(Path.Combine(scratch.Root, "whole.script"), File.ReadAllText(chill) + File.ReadAllText(after));

        string transcript = CliTranscript.Run(scratch.Root,
            ["module", "validate", "tactics-orders", "--modules", ".", "--modules", Art],
            [.. Play, "--extension", "tactics-orders", "--seed", "1", "--script", chill, "--save", "chilled.json"],
            [.. Play, "--extension", "tactics-orders", "--load", "chilled.json", "--script", after, "--save", "resumed.json"]);
        Assert.Contains("Ada loses 1 hit points (19 left).\n  Ada is Chilled.", transcript, StringComparison.Ordinal);
        Assert.Contains("A dirge rises from the dark", transcript, StringComparison.Ordinal);
        Assert.Contains("Brom's Javelin: windup (0-300 ms).", transcript, StringComparison.Ordinal);
        Assert.Contains("tactics-orders's op start_action was refused: Ada can't Javelin: nothing in reach.", transcript, StringComparison.Ordinal);
        Assert.Contains("Skipped: Brom is busy: Spear windup until 6700 ms.", transcript, StringComparison.Ordinal);
        Golden.Verify("tactics-orders-play.txt", transcript);

        // The save was taken with Ada chilled and the chill's timer running: it resumes to the
        // very save a run straight through makes.
        Assert.Contains("chilled", File.ReadAllText(Path.Combine(scratch.Root, "chilled.json")), StringComparison.Ordinal);
        CliTranscript.Run(scratch.Root, [.. Play, "--extension", "tactics-orders", "--seed", "1", "--script", "whole.script", "--save", "whole.json"]);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
    }

    [Fact]
    public void TheOrdersAreTheSameAsTypeScriptAndAsCSharp()
    {
        using TempModules scratch = new();
        CampaignTests.Copy(TacticsMovementTests.Fixtures, scratch.Root);
        File.WriteAllText(
            Path.Combine(scratch.Root, "whole.script"),
            File.ReadAllText(CampaignTests.Script("tactics-orders.script")) + File.ReadAllText(CampaignTests.Script("tactics-orders-after.script")));
        CliTranscript.Run(scratch.Root, ["module", "validate", "tactics-orders", "--modules", ".", "--modules", Art]);
        string[] play = [.. Play, "--seed", "1", "--script", "whole.script"];

        string script = Lines(CliTranscript.Run(scratch.Root, [.. play, "--extension", "tactics-orders"]))
            .Where(line => !line.StartsWith("  tactics-orders: {", StringComparison.Ordinal))
            .Select(line => line.Replace("tactics-orders's op start_action was refused: ", "Can't: ", StringComparison.Ordinal))
            .Aggregate((all, line) => all + "\n" + line);
        string native = Lines(CliTranscript.RunUnder(TalesDomains.Build([new GraveOrders()]), scratch.Root, play))
            .Aggregate((all, line) => all + "\n" + line);

        Assert.Contains("Brom is Chilled.", native, StringComparison.Ordinal);
        Assert.Equal(script, native);
    }

    [Fact]
    public void ActAllOnASteppedClockRunsUntilEveryStarterIsFree()
    {
        using TempModules scratch = new();
        CampaignTests.Copy(TacticsMovementTests.Fixtures, scratch.Root);
        string campaign = Path.Combine(scratch.Root, "tactics-crawler", "campaign.json");
        string text = File.ReadAllText(campaign);
        const string realTime = "\"clock\": { \"mode\": \"real_time\", \"step_ms\": 20 }";
        Assert.Contains(realTime, text, StringComparison.Ordinal);
        File.WriteAllText(campaign, text.Replace(realTime, realTime.Replace("real_time", "stepped", StringComparison.Ordinal), StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(scratch.Root, "stepped.script"), """
            interact
            interact
            interact
            act javelin 1
            act javelin all
            act javelin all
            act spear all
            """);

        string transcript = CliTranscript.Run(scratch.Root, [.. Play, "--seed", "1", "--script", "stepped.script"]);

        // The first order runs the clock until Ada recovers; the second starts both, and runs
        // until both have recovered, so the third finds both free again. With the ghoul down,
        // nobody can thrust: the order is refused, with each one's reason, and no time passes.
        Assert.Contains("> act javelin all\n  Ada's Javelin: windup (660-960 ms).", transcript, StringComparison.Ordinal);
        Assert.Contains("Brom's Javelin: windup (660-960 ms).", transcript, StringComparison.Ordinal);
        Assert.Contains("> act javelin all\n  Ada's Javelin: windup (1320-1620 ms).", transcript, StringComparison.Ordinal);
        Assert.Contains("Brom finishes Javelin at 1970 ms.", transcript, StringComparison.Ordinal);
        Assert.DoesNotContain("Skipped:", transcript, StringComparison.Ordinal);
        Assert.Contains("> act spear all\n  Can't: Ada can't Spear: nothing in reach. Brom can't Spear: nothing in reach.\n", transcript, StringComparison.Ordinal);
    }

    private static readonly string[] Play = ["play", "--campaign", "tactics-crawler", "--modules", ".", "--modules", Art];

    /// <summary>The repository's modules, for placeholder-art.</summary>
    private static string Art => Path.Combine(Rules.RepositoryRoot, "modules");

    /// <summary>A transcript's lines without its command lines, which name how each run was set up.</summary>
    private static IEnumerable<string> Lines(string transcript) =>
        transcript.Split('\n').Where(line => !line.StartsWith("$ ", StringComparison.Ordinal));
}
