using RustyTales.Cli;
using RustyTales.Core.Domains;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// The real-time tactics domain's hook points answered from TypeScript (Den 11561), by two
/// extension modules of scripts beside the tactics fixtures (<c>Fixtures/tactics</c>):
/// <c>tactics-drill</c> for the skirmish (a targeting preference, an interrupt rule and a
/// follow-up that runs a small state machine on a script timer) and <c>tactics-wits</c> for the
/// crawler (an AI score, and an objective kept from the domain's defeat events). The fixtures are copied to scratch, since validating compiles the
/// scripts through Node beside their sources.
/// </summary>
public sealed class TacticsScriptTests
{
    [Fact]
    public void TheSkirmishDrillAimsAlongEachFileAndHoldsReloadsOnATimerAndASaveMidTimerResumesExactly()
    {
        using TempModules scratch = new();
        Copy(scratch);
        string drill = CampaignTests.Script("tactics-drill.script");
        string after = CampaignTests.Script("tactics-drill-after.script");
        string aim = CampaignTests.Script("tactics-drill-aim.script");
        File.WriteAllText(Path.Combine(scratch.Root, "whole.script"), File.ReadAllText(drill) + File.ReadAllText(after));

        string transcript = CliTranscript.Run(scratch.Root,
            ["module", "validate", "tactics-drill", "--modules", ".", "--modules", Art],
            ["play", "--campaign", "tactics-skirmish", "--modules", ".", "--modules", Art, "--extension", "tactics-drill", "--seed", "1", "--script", drill, "--save", "hold.json"],
            ["play", "--campaign", "tactics-skirmish", "--modules", ".", "--modules", Art, "--extension", "tactics-drill", "--load", "hold.json", "--script", after, "--save", "resumed.json"],
            ["play", "--campaign", "tactics-skirmish", "--modules", ".", "--modules", Art, "--extension", "tactics-drill", "--seed", "1", "--script", aim]);
        Assert.Contains("Can't: Hale is busy: Reload windup until 2600 ms.", transcript, StringComparison.Ordinal);
        Assert.Contains("Hale's Reload is cut short in its windup at 2300 ms", transcript, StringComparison.Ordinal);
        Assert.Contains("Hale's Aimed shot aims at Raider scout.", transcript, StringComparison.Ordinal);
        Assert.Contains("Pike's Aimed shot aims at Raider lead.", transcript, StringComparison.Ordinal);
        Golden.Verify("tactics-drill-play.txt", transcript);

        // The save was taken with the hold up and its timer due: it resumes to the very save a
        // run straight through makes.
        string hold = File.ReadAllText(Path.Combine(scratch.Root, "hold.json"));
        Assert.Contains("\"timer\": \"steady\"", hold, StringComparison.Ordinal);
        Assert.Contains("\"drill\": \"hold\"", hold, StringComparison.Ordinal);
        CliTranscript.Run(scratch.Root, ["play", "--campaign", "tactics-skirmish", "--modules", ".", "--modules", Art, "--extension", "tactics-drill", "--seed", "1", "--script", "whole.script", "--save", "whole.json"]);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));

        // Without the drill, the fixture's data decides: the bayonet cuts the reload short at
        // once, and both muskets take the aimed shot's centre choice, the lead.
        string plain = CliTranscript.Run(scratch.Root,
            ["play", "--campaign", "tactics-skirmish", "--modules", ".", "--modules", Art, "--seed", "1", "--script", drill],
            ["play", "--campaign", "tactics-skirmish", "--modules", ".", "--modules", Art, "--seed", "1", "--script", aim]);
        Assert.Contains("Hale's Reload is cut short in its windup at 700 ms", plain, StringComparison.Ordinal);
        Assert.Contains("Hale's Aimed shot aims at Raider lead.", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCrawlersLurkerSkulksUntilTheScriptsScoreSaysPounce()
    {
        using TempModules scratch = new();
        Copy(scratch);
        string crossing = CampaignTests.Script("tactics-crossing.script");
        string transcript = CliTranscript.Run(scratch.Root,
            ["module", "validate", "tactics-wits", "--modules", ".", "--modules", Art],
            ["play", "--campaign", "tactics-crawler", "--modules", ".", "--modules", Art, "--extension", "tactics-wits", "--seed", "1", "--script", crossing]);
        Assert.Contains("Lurker goes from lurk to skulk at 500 ms", transcript, StringComparison.Ordinal);
        Assert.Contains("Lurker goes from lurk to pounce at 4700 ms", transcript, StringComparison.Ordinal);
        Golden.Verify("tactics-crossing-play.txt", transcript);

        // The lurk behavior's own scores always pounce.
        string plain = CliTranscript.Run(scratch.Root, ["play", "--campaign", "tactics-crawler", "--modules", ".", "--modules", Art, "--seed", "1", "--script", crossing]);
        Assert.Contains("Lurker goes from lurk to pounce at 500 ms", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCatacombObjectiveIsKeptFromTheDomainsDefeatEvents()
    {
        // tactics-wits handles tactics.member_down and tactics.body_defeated in the catacomb: it
        // counts each monster member felled, with who felled it, and meets its objective when the
        // second body, the rat pack, is beaten.
        using TempModules scratch = new();
        Copy(scratch);
        string transcript = CliTranscript.Run(scratch.Root,
            ["module", "validate", "tactics-wits", "--modules", ".", "--modules", Art],
            ["play", "--campaign", "tactics-crawler", "--modules", ".", "--modules", Art, "--extension", "tactics-wits", "--seed", "1", "--script", CampaignTests.Script("tactics-catacomb.script"), "--save", "clear.json"]);
        Assert.Contains("Objective: Ada fells tactics-crawler.catacomb.ghoul of ghoul at 1700 ms (1 felled).", transcript, StringComparison.Ordinal);
        Assert.Contains("Objective met at 5750 ms: the catacomb is clear, 4 felled.", transcript, StringComparison.Ordinal);
        Assert.Contains("\"clear\": true", File.ReadAllText(Path.Combine(scratch.Root, "clear.json")), StringComparison.Ordinal);
        Golden.Verify("tactics-catacomb-objective.txt", transcript);
    }

    [Fact]
    public void TheLurkersScoreIsTheSameRuleAsDataAsTypeScriptAndAsCSharp()
    {
        using TempModules scratch = new();
        Copy(scratch);
        string crossing = CampaignTests.Script("tactics-crossing.script");
        string[] play = ["play", "--campaign", "tactics-crawler", "--modules", ".", "--modules", Art, "--seed", "1", "--script", crossing];
        CliTranscript.Run(scratch.Root, ["module", "validate", "tactics-wits", "--modules", ".", "--modules", Art]);

        // TypeScript: the tactics-wits extension's hook.
        string script = Play(CliTranscript.Run(scratch.Root, [.. play, "--extension", "tactics-wits"]));

        // C#: a native-style domain answering the same hook point.
        string native = Play(CliTranscript.RunUnder(TalesDomains.Build([new LurkerWits()]), scratch.Root, play));

        // Data: the behavior's own score, rewritten to the same rule.
        string wits = Path.Combine(scratch.Root, "tactics-rules", "wits.json");
        string text = File.ReadAllText(wits);
        const string pounce = "\"state\": \"pounce\", \"when\": \"behavior.foes_seen > 0\", \"score\": \"2\"";
        Assert.Contains(pounce, text, StringComparison.Ordinal);
        File.WriteAllText(wits, text.Replace(pounce, pounce.Replace("\"2\"", "\"3 - behavior.distance\"", StringComparison.Ordinal), StringComparison.Ordinal));
        string data = Play(CliTranscript.Run(scratch.Root, play));

        Assert.Contains("Lurker goes from lurk to skulk at 500 ms", script, StringComparison.Ordinal);
        Assert.Equal(script, native);
        Assert.Equal(script, data);
    }

    [Fact]
    public void ATypeErrorInATacticsHookAndAHookForAPointNobodyRegistersAreReported()
    {
        using TempModules scratch = new();
        Copy(scratch);
        string wits = Path.Combine(scratch.Root, "tactics-wits", "scripts", "wits.ts");

        // The score is a number: a text answer doesn't typecheck.
        File.WriteAllText(wits, """
            hook("tactics.behavior_score", (query) => query.to === "pounce" ? "high" : undefined);
            """);
        string typed = Validate(scratch);
        Assert.Contains("error[script.ts2", typed, StringComparison.Ordinal);
        Assert.Contains("scripts/wits.ts(1,", typed, StringComparison.Ordinal);

        // No domain registers tactics.pounce.
        File.WriteAllText(wits, """
            hook("tactics.pounce", () => true);
            """);
        string unknown = Validate(scratch);
        Assert.Contains("tactics.pounce", unknown, StringComparison.Ordinal);
        Assert.Contains("[exit 1]", unknown, StringComparison.Ordinal);
    }

    /// <summary>The repository's modules, for placeholder-art.</summary>
    private static string Art => Path.Combine(Rules.RepositoryRoot, "modules");

    private static void Copy(TempModules scratch) => CampaignTests.Copy(TacticsMovementTests.Fixtures, scratch.Root);

    private static string Validate(TempModules scratch) =>
        CliTranscript.Run(scratch.Root, ["module", "validate", "tactics-wits", "--modules", ".", "--modules", Art]);

    /// <summary>A play transcript without its command line, which names how the run was set up.</summary>
    private static string Play(string transcript) =>
        string.Join('\n', transcript.Split('\n').Where(line => !line.StartsWith("$ ", StringComparison.Ordinal)));

    /// <summary>The lurker's judgement as a native-style domain: the same rule as tactics-wits' script.</summary>
    private sealed class LurkerWits : ITalesDomain
    {
        public string Id => "lurker-wits";

        public string Description => "Test drill: the lurker pounces within two steps.";

        public void Register(DomainRegistration domain) =>
            domain.Hook(TacticsHooks.BehaviorScore, "lurker-wits.score", "Score the lurker's pounce 3 - distance.", (_, query) =>
                query.At.Behavior == "tactics-rules:lurk" && query.At.To == "pounce" ? new BehaviorScoreAnswer(3 - query.At.Distance) : null);
    }
}
