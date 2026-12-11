using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// The tactics domain's party formation (Den task 11558): N×M positions, screens and
/// exposure, a draft apart from the committed formation, and a timed re-forming, on the
/// crawler's two rows and the skirmish's square in <c>Fixtures/tactics</c>.
/// </summary>
public sealed class TacticsFormationTests
{
    private static string Fixtures => TacticsMovementTests.Fixtures;

    private static string Crawler => TacticsMovementTests.Crawler;

    private static string Skirmish => Path.Combine(Fixtures, "tactics-skirmish");

    private static string CrawlerFormation => CampaignTests.Script("tactics-crawler-formation.script");

    private static string SkirmishFormation => CampaignTests.Script("tactics-skirmish-formation.script");

    [Fact]
    public void TheCrawlerDraftsAndReformsItsRowsAndAStoneCutsAReformingShort()
    {
        using TempModules scratch = new();
        Golden.Verify("tactics-crawler-formation.txt", CliTranscript.Run(scratch.Root,
            ["play", "--campaign", Crawler, "--modules", Fixtures, "--seed", "1", "--script", CrawlerFormation]));
    }

    [Fact]
    public void TheSquadPlansItsSquareAroundAFixedCommanderAndReformsWhileFiring()
    {
        using TempModules scratch = new();
        Golden.Verify("tactics-skirmish-formation.txt", CliTranscript.Run(scratch.Root,
            ["schema", "formation"],
            ["play", "--campaign", Skirmish, "--modules", Fixtures, "--seed", "1", "--script", SkirmishFormation]));
    }

    [Theory]
    [InlineData("crawler", "wait 300ms")]
    [InlineData("skirmish", "wait 300ms")]
    [InlineData("crawler", "formation place brom front-right")]
    public void ASaveTakenMidReformingOrMidDraftResumesExactly(string fixture, string splitAfter)
    {
        (string campaign, string script) = fixture == "crawler" ? (Crawler, CrawlerFormation) : (Skirmish, SkirmishFormation);
        using TempModules scratch = new();
        string[] lines = File.ReadAllLines(script).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        int split = Array.IndexOf(lines, splitAfter) + 1;
        Assert.True(split > 0);
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);

        JsonElement whole = TacticsMovementTests.Play(scratch, "--campaign", campaign, "--seed", "1", "--script", script, "--save", "whole.json");
        TacticsMovementTests.Play(scratch, "--campaign", campaign, "--seed", "1", "--script", "first.script", "--save", "half.json");
        string half = File.ReadAllText(Path.Combine(scratch.Root, "half.json"));
        Assert.Contains(splitAfter.StartsWith("wait", StringComparison.Ordinal) ? "\"change\"" : "\"draft\"", half, StringComparison.Ordinal);
        JsonElement resumed = TacticsMovementTests.Play(scratch, "--campaign", campaign, "--load", "half.json", "--script", "second.script", "--save", "resumed.json");

        List<string> resumedSteps = TacticsMovementTests.Steps(resumed);
        Assert.Equal(TacticsMovementTests.Steps(whole).TakeLast(resumedSteps.Count).ToList(), resumedSteps);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
    }

    [Fact]
    public void AReformingPlaysTheSameAtAnyFrameRate()
    {
        string whole = TacticsMovementTests.Run(ms => [ms], CrawlerFormation, Crawler);
        Assert.Contains("The party has re-formed", whole, StringComparison.Ordinal);
        Assert.Contains("re-forming is cut short", whole, StringComparison.Ordinal);
        Assert.Equal(whole, TacticsMovementTests.Run(ms => Enumerable.Repeat(1, ms), CrawlerFormation, Crawler));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 60), CrawlerFormation, Crawler));
    }

    [Fact]
    public void ACSharpHookDecidesWhoScreensAnApproach()
    {
        // Without a hook, the nearer candidate screens: both front positions cover the centre, and Ada's is listed first.
        (_, CampaignRunner plain) = TacticsMovementTests.Start(Crawler);
        Assert.Equal("Ada", ScreenOf(plain, "front", "center"));

        // A module's hook (here: the commander-style tie-break Rifles keeps in its own domain) answers first.
        (_, CampaignRunner hooked) = TacticsMovementTests.Start(Crawler, domains: TalesDomains.Build([new LastStands()]));
        Assert.Equal("Brom", ScreenOf(hooked, "front", "center"));

        // An answer that isn't a candidate leaves the approach exposed, as null does.
        Assert.Null(ScreenOf(hooked, "rear", "left"));
        FormationFact shown = Assert.Single(hooked.Execute("formation", DeterministicRandom.Shared).OfType<FormationFact>());
        Assert.Contains("front/left", shown.Describe(), StringComparison.Ordinal);
        Assert.DoesNotContain(shown.Coverage, screen => screen.Sector == "front" && screen.Lane == "left" && screen.Member is not null);
    }

    [Theory]
    [InlineData(false, false, "Ada")]
    [InlineData(true, false, "Brom")]
    [InlineData(false, true, "Brom")]
    public void AHitOnThePartyStrikesWhoeverScreensTheApproachItComesFrom(bool reformed, bool hooked, string struck)
    {
        // The corridor's archer shoots down the party's front centre lane, which both front positions screen.
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Crawler, domains: hooked ? TalesDomains.Build([new LastStands()]) : null);
        runner.Execute("interact", DeterministicRandom.Shared);
        if (reformed)
        {
            runner.Execute("formation place ada back-left", DeterministicRandom.Shared);
            runner.Execute("formation execute", DeterministicRandom.Shared);
            Assert.Contains(runner.Advance(1000, DeterministicRandom.Shared).OfType<FormationChangeFact>(), change => change.Status == "done");
        }

        runner.Execute("act bone_bolt archer", DeterministicRandom.Shared);
        BodyHitFact hit = Assert.Single(runner.Advance(1200, DeterministicRandom.Shared).OfType<BodyHitFact>(), fact => fact.Struck == "party");
        Assert.Equal(struck, hit.Member);
    }

    [Fact]
    public void ReorderingThePartyMovesNobodyInTheFormationDraftOrChange()
    {
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Skirmish);
        string Places(FormationFact fact) => string.Join(", ", fact.Places.Select(place => $"{place.Id} {place.Member ?? "-"}"));
        FormationFact Show(string command) => Assert.Single(runner.Execute(command, DeterministicRandom.Shared).OfType<FormationFact>());

        // Before any re-forming: Rook keeps the fixed commander's place, and coverage doesn't change.
        FormationFact before = Show("formation");
        Assert.Contains("commander Rook", Places(before), StringComparison.Ordinal);
        Assert.Empty(runner.Execute("reorder 1 3", DeterministicRandom.Shared).OfType<RefusedFact>());
        FormationFact after = Show("formation");
        Assert.Equal(Places(before), Places(after));
        Assert.Equal(before.Coverage, after.Coverage);

        // With a draft open, a reorder changes neither the draft nor the committed formation.
        FormationFact draft = Show("formation place hale front-left");
        runner.Execute("reorder 1 2", DeterministicRandom.Shared);
        Assert.Equal(Places(draft), Places(Show("formation preview")));
        Assert.Equal(Places(before), Places(Show("formation")));

        // Mid-change, too; only the change's completion moves anyone.
        runner.Execute("formation execute", DeterministicRandom.Shared);
        runner.Execute("reorder 1 3", DeterministicRandom.Shared);
        Assert.Equal(Places(before), Places(Show("formation")));
        runner.Advance(1000, DeterministicRandom.Shared);
        FormationFact done = Show("formation");
        Assert.Contains("front-left Hale", Places(done), StringComparison.Ordinal);
        Assert.Contains("commander Rook", Places(done), StringComparison.Ordinal);
    }

    [Fact]
    public void MembersTheIntroRecruitsHaveSavedPositionsBeforeTheFirstCommand()
    {
        // The skirmish starts with Hale alone; its intro recruits Pike, then Rook.
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string skirmish = Path.Combine(modules.Root, "tactics-skirmish");
        string campaignFile = Path.Combine(skirmish, "campaign.json");
        JsonArray definitions = JsonNode.Parse(File.ReadAllText(campaignFile))!.AsArray();
        JsonObject campaign = definitions.OfType<JsonObject>().Single(definition => (string?)definition["type"] == "campaign");
        campaign["starting_party"] = new JsonArray("hale");
        campaign["intro"] = "join_pike";
        definitions.Add(JsonNode.Parse("""{ "type": "event", "id": "join_pike", "kind": "join", "npc": "pike", "next": "join_rook" }"""));
        definitions.Add(JsonNode.Parse("""{ "type": "event", "id": "join_rook", "kind": "join", "npc": "rook" }"""));
        File.WriteAllText(campaignFile, definitions.ToJsonString());
        (_, CampaignRunner runner) = TacticsMovementTests.Start(skirmish, modules.Root);

        // Before any command, every recruit's position is saved, and the projection reads the same.
        Assert.Equal(["Hale", "Pike", "Rook"], runner.State.Party.Select(member => member.Name).ToArray());
        FormationState state = runner.State.Domains.Get(TacticsFormations.Section);
        Assert.Equal(
            new SortedDictionary<string, string>(StringComparer.Ordinal) { ["Hale"] = "front-center", ["Pike"] = "front-right", ["Rook"] = "commander" },
            state.Committed);
        Assert.Equal(1, runner.FormationRank(runner.State.Party[2]));

        // A reorder as the first command moves nobody: Rook keeps the fixed commander's place.
        runner.Execute("reorder 1 3", DeterministicRandom.Shared);
        Assert.Equal("commander", state.Committed["Rook"]);
        Assert.Equal("front-right", state.Committed["Pike"]);
        Assert.Equal(1, runner.FormationRank(runner.State.Party.Single(member => member.Name == "Rook")));
    }

    [Fact]
    public void ADownedMemberScreensNothing()
    {
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Crawler);
        runner.State.Party[0].Durable.Defeated = true;
        Assert.Equal("Brom", ScreenOf(runner, "front", "center"));
        Assert.Null(ScreenOf(runner, "front", "left"));
    }

    [Fact]
    public void ACampaignWithoutAFormationHasNoRanks()
    {
        using TempModules modules = new();
        string crawler = TacticsMovementTests.CopyFixtures(modules);
        string campaign = Path.Combine(crawler, "campaign.json");
        File.WriteAllText(campaign, File.ReadAllText(campaign).Replace("\"formation\": \"tactics-rules:rows\",", "", StringComparison.Ordinal));
        (_, CampaignRunner runner) = TacticsMovementTests.Start(crawler, modules.Root);

        RefusedFact refused = Assert.Single(runner.Execute("formation", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("no party formation", refused.Reason, StringComparison.Ordinal);
        Assert.Null(runner.FormationRank(runner.State.Party[1]));
        Assert.True(runner.CanMemberMeleeOnMap(2));
        Assert.DoesNotContain(runner.Execute("act bash brom", DeterministicRandom.Shared), fact => fact is RefusedFact);
    }

    [Fact]
    public void ABrokenFormationIsReportedWhereItIsWritten()
    {
        using TempModules modules = new();
        string crawler = TacticsMovementTests.CopyFixtures(modules);
        string formations = Path.Combine(modules.Root, "tactics-rules", "formations.json");
        File.WriteAllText(formations, File.ReadAllText(formations)
            .Replace("""{ "id": "back-right", "name": "Back right", "rank": 1, "file": 1,""", """{ "id": "back-right", "name": "Back right", "rank": 1, "file": 0,""", StringComparison.Ordinal)
            .Replace("""{ "id": "rear-center", "name": "Rear center", "rank": 2, "file": 1, "screens": [ { "sector": "rear", "lane": "center" } ] }""", """{ "id": "rear-center", "name": "Rear center", "rank": 3, "file": 1, "screens": [ { "sector": "rear", "lane": "front" } ] }""", StringComparison.Ordinal)
            .Replace("\"fill\": [\"front-center\",", "\"fill\": [\"captain\",", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(crawler, [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        string report = TacticsMovementTests.Report(set);
        Assert.Contains("formation.positions $[1].positions[3]: Another position already stands at rank 1, file 0.", report, StringComparison.Ordinal);
        Assert.Contains("formation.positions $[2].positions[7]: Rank 3, file 1 is outside the formation's 3 rank(s) and 3 file(s).", report, StringComparison.Ordinal);
        Assert.Contains("formation.positions $[2].positions[7].screens[0].lane: The rear has lanes left, center, right.", report, StringComparison.Ordinal);
        Assert.Contains("formation.positions $[2].fill[0]: The formation has no position 'captain'", report, StringComparison.Ordinal);
    }

    private static string? ScreenOf(CampaignRunner runner, string sector, string lane)
    {
        FormationFact fact = Assert.Single(runner.Execute("formation", DeterministicRandom.Shared).OfType<FormationFact>());
        return fact.Coverage.Single(screen => screen.Sector == sector && screen.Lane == lane).Member;
    }

    /// <summary>A native-style domain that answers tactics.screen in C#: the last candidate stands, and nobody screens the front's left.</summary>
    private sealed class LastStands : ITalesDomain
    {
        public string Id => "last-stands";

        public string Description => "Test: the farthest candidate screens, and the front's left lane is always exposed.";

        public void Register(DomainRegistration domain)
        {
            domain.Hook(FormationHooks.Screen, "last-stands.screen", "The last candidate screens; the front's left is exposed.", (_, query) =>
                (query.Sector, query.Lane) switch
                {
                    ("front", "left") => new ScreenAnswer(null),
                    ("rear", "left") => new ScreenAnswer("Nobody"),
                    _ => query.Candidates.Count > 0 ? new ScreenAnswer(query.Candidates[^1]) : null,
                });
        }
    }
}
