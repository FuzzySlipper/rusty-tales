using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Modules;

namespace RustyTales.Tests;

/// <summary>
/// Tactical bodies' members: the skirmish's bandit yard and the crawler's catacomb, where a
/// lone monster is struck until it is defeated and a group of three that moves as one body
/// acts member by member and falls one by one (<c>Fixtures/tactics</c>, in bandit_yard.json,
/// catacomb.json and tactics-rules/members.json).
/// </summary>
public sealed class TacticsMemberTests
{
    private static string Fixtures => TacticsMovementTests.Fixtures;

    private static string Skirmish => Path.Combine(Fixtures, "tactics-skirmish");

    private static string Crawler => TacticsMovementTests.Crawler;

    private static string YardScript => CampaignTests.Script("tactics-bandit-yard.script");

    private static string CatacombScript => CampaignTests.Script("tactics-catacomb.script");

    [Fact]
    public void TheYardsBanditFallsAndTheBrigandsFallOneByOne()
    {
        using TempModules scratch = new();
        string transcript = CliTranscript.Run(scratch.Root, ["play", "--campaign", Skirmish, "--modules", Fixtures, "--seed", "1", "--script", YardScript]);
        Assert.Contains("Bandit is defeated at [3, 1]", transcript, StringComparison.Ordinal);
        Assert.Contains("The bandit's purse spills", transcript, StringComparison.Ordinal);
        AssertFallInTurn(transcript, "Brigand", "Brigands");
        Golden.Verify("tactics-bandit-yard-play.txt", transcript);
    }

    [Fact]
    public void TheCatacombsGhoulFallsAndTheRatsFallOneByOne()
    {
        using TempModules scratch = new();
        string transcript = CliTranscript.Run(scratch.Root,
            ["module", "validate", Path.Combine(Fixtures, "tactics-rules"), "--modules", Fixtures],
            ["play", "--campaign", Crawler, "--modules", Fixtures, "--seed", "1", "--script", CatacombScript]);
        Assert.Contains("Ghoul is defeated at [4, 0]", transcript, StringComparison.Ordinal);
        Assert.Contains("The ghoul crumbles", transcript, StringComparison.Ordinal);
        AssertFallInTurn(transcript, "Tomb rat", "Rat pack");
        Golden.Verify("tactics-catacomb-play.txt", transcript);
    }

    [Theory]
    [InlineData("yard", "wait 650ms")]
    [InlineData("catacomb", "wait 450ms")]
    public void ASaveTakenWithOneMemberDownResumesExactly(string fixture, string splitAfter)
    {
        (string campaign, string script) = fixture == "yard" ? (Skirmish, YardScript) : (Crawler, CatacombScript);
        using TempModules scratch = new();
        string[] lines = File.ReadAllLines(script).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        int split = Array.IndexOf(lines, splitAfter) + 1;
        Assert.True(split > 0);
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);

        JsonElement whole = TacticsMovementTests.Play(scratch, "--campaign", campaign, "--seed", "1", "--script", script, "--save", "whole.json");
        TacticsMovementTests.Play(scratch, "--campaign", campaign, "--seed", "1", "--script", "first.script", "--save", "half.json");
        string half = File.ReadAllText(Path.Combine(scratch.Root, "half.json"));
        Assert.Contains("\"members\"", half, StringComparison.Ordinal);
        Assert.Contains("\"defeated\": true", half, StringComparison.Ordinal);
        JsonElement resumed = TacticsMovementTests.Play(scratch, "--campaign", campaign, "--load", "half.json", "--script", "second.script", "--save", "resumed.json");

        List<string> resumedSteps = TacticsMovementTests.Steps(resumed);
        Assert.Equal(TacticsMovementTests.Steps(whole).TakeLast(resumedSteps.Count).ToList(), resumedSteps);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
    }

    [Theory]
    [InlineData("yard")]
    [InlineData("catacomb")]
    public void MembersFallTheSameHoweverTimeIsChunked(string fixture)
    {
        (string campaign, string script) = fixture == "yard" ? (Skirmish, YardScript) : (Crawler, CatacombScript);
        string whole = TacticsMovementTests.Run(ms => [ms], script, campaign);
        Assert.Contains("is defeated at", whole, StringComparison.Ordinal);
        Assert.Equal(whole, TacticsMovementTests.Run(ms => Enumerable.Repeat(1, ms), script, campaign));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 30), script, campaign));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 60), script, campaign));
    }

    [Theory]
    [InlineData("tactics-crawler/catacomb.json", "\"members\": [ { \"monster\": \"tactics-rules:tomb_rat\", \"count\": 3 } ]", "\"members\": [ { \"monster\": \"tactics-rules:tomb_rat\", \"count\": 0 } ]", "count is at least 1")]
    [InlineData("tactics-crawler/catacomb.json", "\"members\": [ { \"monster\": \"tactics-rules:tomb_rat\", \"count\": 3 } ]", "\"members\": [ { \"monster\": \"tactics-rules:tomb_rat\", \"count\": 3, \"id\": \"alpha\" } ]", "A member with an id is one member")]
    [InlineData("tactics-crawler/catacomb.json", "\"members\": [ { \"monster\": \"tactics-rules:tomb_rat\", \"count\": 3 } ]", "\"members\": [ { \"monster\": \"tactics-rules:tomb_rat\", \"id\": \"alpha\" }, { \"monster\": \"tactics-rules:tomb_rat\", \"id\": \"alpha\" } ]", "This member's ID would be 'alpha', which members[0] already has")]
    [InlineData("tactics-crawler/catacomb.json", "\"members\": [ { \"monster\": \"tactics-rules:tomb_rat\", \"count\": 3 } ]", "\"members\": [ { \"monster\": \"tactics-rules:tomb_rat\", \"id\": \"rats.2\" }, { \"monster\": \"tactics-rules:tomb_rat\" } ]", "This member's ID would be 'rats.2', which members[0] already has")]
    [InlineData("tactics-crawler/catacomb.json", "\"members\": [ { \"monster\": \"tactics-rules:tomb_rat\", \"count\": 3 } ]", "\"members\": []", "leave members out for a body with none")]
    [InlineData("tactics-crawler/catacomb.json", "\"party\": true }", "\"party\": true, \"members\": [ { \"monster\": \"tactics-rules:ghoul\" } ] }", "The party body's members are the party")]
    [InlineData("tactics-crawler/catacomb.json", "\"party\": true }", "\"party\": true, \"on_defeat\": \"tactics-rules:ghoul_falls\" }", "only other bodies take on_defeat")]
    [InlineData("tactics-crawler/catacomb.json", "\"party\": true }", "\"party\": true, \"formation\": \"tactics-rules:brigand_wedge\" }", "The campaign names the party's formation")]
    [InlineData("tactics-crawler/ossuary.json", "\"behavior\": \"tactics-rules:sniper\" }", "\"behavior\": \"tactics-rules:sniper\", \"formation\": \"tactics-rules:brigand_wedge\" }", "A formation places members")]
    [InlineData("tactics-crawler/catacomb.json", "\"count\": 3 } ]", "\"count\": 4 } ], \"formation\": \"tactics-rules:brigand_wedge\"", "has 4 members, but 'tactics-rules:brigand_wedge' places only 3")]
    public void MembersAreCheckedWhenTheyRead(string file, string find, string replace, string expected)
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string path = Path.Combine(modules.Root, file);
        string text = File.ReadAllText(path);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(path, text.Replace(find, replace, StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Contains(expected, TacticsMovementTests.Report(set), StringComparison.Ordinal);
    }

    [Fact]
    public void ASavedMemberItsBodyNoLongerNamesIsLeftOutWithAWarning()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string script = Path.Combine(modules.Root, "enter.script");
        File.WriteAllLines(script, ["interact", "interact", "interact", "members"]);
        string campaign = Path.Combine(modules.Root, "tactics-crawler");
        string first = CliTranscript.Run(modules.Root, ["play", "--campaign", campaign, "--modules", modules.Root, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--seed", "1", "--script", script, "--save", "save.json"]);
        Assert.True(File.Exists(Path.Combine(modules.Root, "save.json")), first);

        string catacomb = Path.Combine(campaign, "catacomb.json");
        File.WriteAllText(catacomb, File.ReadAllText(catacomb).Replace("\"count\": 3", "\"count\": 2", StringComparison.Ordinal));
        File.WriteAllLines(script, ["members"]);
        string transcript = CliTranscript.Run(modules.Root, ["play", "--campaign", campaign, "--modules", modules.Root, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--load", "save.json", "--script", script]);
        Assert.Contains("'rats' has no member 'rats.3' any more", transcript, StringComparison.Ordinal);
        Assert.DoesNotContain("Tomb rat 3", transcript, StringComparison.Ordinal);
        Assert.Contains("Tomb rat 2 (rats.2)", transcript, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"windup_ms\": \"400\"", "\"windup_ms\": \"self.hp * 300\"", "Brigand 1's Cudgel: windup (4300-4900 ms).", true)]
    [InlineData("\"windup_ms\": \"400\"", "\"windup_ms\": \"400\", \"requires\": \"self.hp >= 2\"", "Brigand 1's Cudgel: windup (4300-4700 ms).", true)]
    [InlineData("\"windup_ms\": \"400\"", "\"windup_ms\": \"400\", \"requires\": \"self.hp > 2\"", "'s Cudgel: windup", false)]
    public void AMonsterMembersActionReadsItsOwnStateAsSelf(string find, string replace, string expected, bool present)
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string actions = Path.Combine(modules.Root, "tactics-rules", "members.json");
        string text = File.ReadAllText(actions);
        int at = text.IndexOf("\"id\": \"brigand_cudgel\"", StringComparison.Ordinal);
        int windup = text.IndexOf(find, at, StringComparison.Ordinal);
        File.WriteAllText(actions, text[..windup] + replace + text[(windup + find.Length)..]);
        string transcript = CliTranscript.Run(modules.Root, ["play", "--campaign", Path.Combine(modules.Root, "tactics-skirmish"), "--modules", modules.Root, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--seed", "1", "--script", YardScript]);
        Assert.DoesNotContain("error", transcript, StringComparison.OrdinalIgnoreCase);
        if (present)
        {
            Assert.Contains(expected, transcript, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain(expected, transcript, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AGroupsMembersHoldTheirFormationsPositionsThroughASave()
    {
        using TempModules scratch = new();
        string[] lines = File.ReadAllLines(YardScript).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        File.WriteAllLines(Path.Combine(scratch.Root, "enter.script"), lines[..4]);
        TacticsMovementTests.Play(scratch, "--campaign", Skirmish, "--seed", "1", "--script", "enter.script", "--save", "save.json");
        string save = File.ReadAllText(Path.Combine(scratch.Root, "save.json"));
        Assert.Contains("\"places\": {", save, StringComparison.Ordinal);
        File.WriteAllLines(Path.Combine(scratch.Root, "members.script"), ["members"]);
        string transcript = CliTranscript.Run(scratch.Root, ["play", "--campaign", Skirmish, "--modules", Fixtures, "--load", "save.json", "--script", "members.script"]);
        foreach (string held in new[] { "Brigand 1 (brigands.1) of Brigands at 0,-1", "Brigand 2 (brigands.2) of Brigands at -1,0", "Brigand 3 (brigands.3) of Brigands at 1,0" })
        {
            Assert.Contains(held, transcript, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SchemaDescribesMembers()
    {
        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "tactics"], output, Rules.RepositoryRoot));
        string tactics = output.ToString();
        foreach (string field in new[] { "members (optional)", "monster (required)", "count (optional)", "on_defeat (optional)" })
        {
            Assert.Contains(field, tactics, StringComparison.Ordinal);
        }
    }

    /// <summary>The group's members fall in the order it lists them, each before the body is defeated.</summary>
    private static void AssertFallInTurn(string transcript, string member, string body)
    {
        int first = transcript.IndexOf($"{member} 1 of {body} is down", StringComparison.Ordinal);
        int second = transcript.IndexOf($"{member} 2 of {body} is down", StringComparison.Ordinal);
        int third = transcript.IndexOf($"{member} 3 of {body} is down", StringComparison.Ordinal);
        int defeated = transcript.IndexOf($"{body} is defeated", StringComparison.Ordinal);
        Assert.True(first >= 0 && first < second && second < third && third < defeated, transcript);
        foreach (int n in new[] { 1, 2, 3 })
        {
            Assert.Contains($"{member} {n}'s ", transcript, StringComparison.Ordinal);
        }
    }
}
