using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// The tactics domain's party formation (Den tasks 11558 and 11581): an N×M board, blows
/// and reach cast through it, a draft apart from the committed formation, and a timed
/// re-forming, on the crawler's two rows and the skirmish's square in <c>Fixtures/tactics</c>.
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
    [InlineData("tactics-crawler", "tactics-crawler-blows")]
    [InlineData("tactics-skirmish", "tactics-skirmish-blows")]
    public void BlowsFromEverySideAreCastThroughTheBoardAndPassAFallenMember(string fixture, string name)
    {
        // The yard is in each fixture; the test starts the campaign there.
        using TempModules scratch = new();
        TacticsMovementTests.CopyFixtures(scratch);
        string campaign = Path.Combine(scratch.Root, fixture);
        StartInTheYard(campaign);
        Golden.Verify($"{name}.txt", CliTranscript.Run(scratch.Root,
            ["play", "--campaign", campaign, "--modules", ".", "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--seed", "1", "--script", CampaignTests.Script($"{name}.script")]));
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

    [Theory]
    [InlineData(0, 0, "front", 1)]
    [InlineData(3, 0, "front", 1)]
    [InlineData(3, 1, "front", 1)]
    [InlineData(3, 2, "front", 2)]
    [InlineData(3, -2, "front", 0)]
    [InlineData(2, 2, "front", 2)]
    [InlineData(-2, -2, "rear", 0)]
    [InlineData(-3, 1, "rear", 1)]
    [InlineData(1, 3, "right", 1)]
    [InlineData(2, 3, "right", 0)]
    [InlineData(-2, -3, "left", 2)]
    public void ABlowComesInFromTheFartherSideAlongTheLineItsSlantPicks(int ahead, int side, string sector, int line)
    {
        // The square: three files, three ranks, edge_ratio 1 (a diagonal comes in along the edge).
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Skirmish);
        Assert.Equal((sector, line), Shape(runner).Approach(ahead, side));
    }

    [Fact]
    public void TheEdgeRatioPullsBlowsTowardTheMiddleLines()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string formations = Path.Combine(modules.Root, "tactics-rules", "formations.json");
        File.WriteAllText(formations, File.ReadAllText(formations).Replace("\"fill\": [", "\"edge_ratio\": 3, \"fill\": [", StringComparison.Ordinal));
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Path.Combine(modules.Root, "tactics-skirmish"), modules.Root);
        FormationShape shape = Shape(runner);

        // Two aside in three ahead comes in along the edge file by default (the theory above); here
        // along the middle one, and so does even a diagonal.
        Assert.Equal(("front", 1), shape.Approach(3, 2));
        Assert.Equal(("front", 1), shape.Approach(3, 3));
        Assert.Equal(("rear", 1), shape.Approach(-2, -2));
    }

    [Fact]
    public void ACSharpHookOverTheCastExposesTheCommanderThroughAGap()
    {
        // The square: Hale front center, Pike front right, Rook the commander; every other position is empty.
        // The cast passes the empty front left and its file, and strikes the nearest line's Hale.
        (_, CampaignRunner plain) = TacticsMovementTests.Start(Skirmish);
        Assert.Equal("Hale", StruckFrom(plain, "front", 0));
        Assert.Equal("Rook", StruckFrom(plain, "right", 1));

        // Rifles' rule, from its own domain: a gap where the blow comes in exposes the commander.
        (_, CampaignRunner rifles) = TacticsMovementTests.Start(Skirmish, domains: TalesDomains.Build([new GapExposesTheCommander()]));
        Assert.Equal("Rook", StruckFrom(rifles, "front", 0));
        Assert.Equal("Hale", StruckFrom(rifles, "front", 1));
        Assert.Equal("Pike", StruckFrom(rifles, "front", 2));
        Assert.Equal("Rook", StruckFrom(rifles, "left", 0));
        FormationFact shown = Assert.Single(rifles.Execute("formation", DeterministicRandom.Shared).OfType<FormationFact>());
        Assert.Contains("front/0", shown.Describe(), StringComparison.Ordinal);

        // With the commander down, the hook has nobody to expose and the cast's own answer stands.
        rifles.State.Party.Single(member => member.Name == "Rook").Durable.Defeated = true;
        Assert.Equal("Hale", StruckFrom(rifles, "front", 0));
    }

    [Fact]
    public void AModulesScriptAnswersTheScreenFromTheCastsPath()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string skirmish = Path.Combine(modules.Root, "tactics-skirmish");
        string manifest = Path.Combine(skirmish, "module.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"provenance\"", "\"scripts\": { \"files\": [\"scripts/gap.ts\"] },\n  \"provenance\"", StringComparison.Ordinal));
        modules.Write(Path.Combine("tactics-skirmish", "scripts", "gap.ts"), """
            hook("tactics.screen", (query) => query.path[0].strikeable ? undefined : query.path.find((step) => step.roles.includes("commander") && step.strikeable)?.member);
            """);
        modules.Write(Path.Combine("tactics-skirmish", "scripts", "out", "gap.js"), """
            "use strict";
            hook("tactics.screen", function (query) {
                if (query.path[0].strikeable) { return undefined; }
                var commander = query.path.filter(function (step) { return step.roles.indexOf("commander") >= 0 && step.strikeable && step.line === 1 && step.rank === 1; });
                return commander.length > 0 ? commander[0].member : undefined;
            });
            """);

        (_, CampaignRunner runner) = TacticsMovementTests.Start(skirmish, modules.Root);
        Assert.Equal("Rook", StruckFrom(runner, "front", 0));
        Assert.Equal("Hale", StruckFrom(runner, "front", 1));
    }

    [Theory]
    [InlineData(false, false, "Ada")]
    [InlineData(true, false, "Ada")]
    [InlineData(true, true, "Brom")]
    public void AHitOnThePartyStrikesWhomTheCastFromItsSideReaches(bool reformed, bool hooked, string struck)
    {
        // The corridor's archer shoots straight down the party's front: file 0, Ada's.
        // Re-formed, Ada stands behind the empty front left, and the cast passes it to her;
        // a hook that keeps blows on the front rank strikes Brom there instead.
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Crawler, domains: hooked ? TalesDomains.Build([new FrontRankFirst()]) : null);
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
    public void TheCastPassesAMemberWhoCantBeStruckAndReachesPastThem()
    {
        // Brom behind Ada in file 0: a blow down it strikes Ada, and Brom can't reach past her.
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Crawler);
        runner.Execute("formation place brom back-left", DeterministicRandom.Shared);
        runner.Execute("formation execute", DeterministicRandom.Shared);
        runner.Advance(1000, DeterministicRandom.Shared);
        Character ada = runner.State.Party[0];
        Character brom = runner.State.Party[1];
        Assert.Equal("Ada", StruckFrom(runner, "front", 0));
        Assert.Equal(1, runner.FormationDepth(brom));
        Assert.False(runner.CanMemberMeleeOnMap(2));

        // The rows' strikeable is self.hp > 0: at 0 hit points Ada is passed over, though still in the fight.
        ada.Tracks["hp"].Current = 0;
        Assert.False(ada.Durable.Defeated);
        Assert.Equal("Brom", StruckFrom(runner, "front", 0));
        Assert.Equal(0, runner.FormationDepth(brom));
        Assert.True(runner.CanMemberMeleeOnMap(2));

        // Out of the fight, she is passed over whatever strikeable says.
        ada.Tracks["hp"].Current = 20;
        ada.Durable.Defeated = true;
        Assert.Equal("Brom", StruckFrom(runner, "front", 0));
        Assert.Equal(0, runner.FormationDepth(brom));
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
            .Replace("""{ "id": "back-right", "name": "Back right", "rank": 1, "file": 1 }""", """{ "id": "back-right", "name": "Back right", "rank": 1, "file": 0 }""", StringComparison.Ordinal)
            .Replace("""{ "id": "rear-center", "name": "Rear center", "rank": 2, "file": 1 }""", """{ "id": "rear-center", "name": "Rear center", "rank": 3, "file": 1 }""", StringComparison.Ordinal)
            .Replace("\"fill\": [\"front-center\",", "\"edge_ratio\": 0, \"fill\": [\"captain\",", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(crawler, [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        string report = TacticsMovementTests.Report(set);
        Assert.Contains("formation.positions $[1].positions[3]: Another position already stands at rank 1, file 0.", report, StringComparison.Ordinal);
        Assert.Contains("formation.positions $[2].positions[7]: Rank 3, file 1 is outside the formation's 3 rank(s) and 3 file(s).", report, StringComparison.Ordinal);
        Assert.Contains("formation.positions $[2].edge_ratio: edge_ratio is a positive number", report, StringComparison.Ordinal);
        Assert.Contains("formation.positions $[2].fill[0]: The formation has no position 'captain'", report, StringComparison.Ordinal);
    }

    private static FormationShape Shape(CampaignRunner runner) =>
        FormationShape.Read(runner.Rules, runner.Rules.Reference(runner.State.Campaign, "$.formation"));

    /// <summary>Starts <paramref name="campaign"/> (a copy) in its yard.</summary>
    private static void StartInTheYard(string campaign)
    {
        string file = Path.Combine(campaign, "campaign.json");
        JsonArray definitions = JsonNode.Parse(File.ReadAllText(file))!.AsArray();
        JsonObject definition = definitions.OfType<JsonObject>().Single(entry => (string?)entry["type"] == "campaign");
        definition["start"] = new JsonObject { ["area"] = "yard", ["entry"] = "gate" };
        File.WriteAllText(file, definitions.ToJsonString());
    }

    /// <summary>Who a blow from <paramref name="sector"/> along <paramref name="line"/> strikes, as the formation command reports it.</summary>
    private static string? StruckFrom(CampaignRunner runner, string sector, int line)
    {
        FormationFact fact = Assert.Single(runner.Execute("formation", DeterministicRandom.Shared).OfType<FormationFact>());
        return fact.Coverage.Single(approach => approach.Sector == sector && approach.Line == line).Member;
    }

    /// <summary>
    /// Rifles' screening rule as a native-style domain answering tactics.screen over the cast: when the
    /// position a blow comes in at holds nobody who can be struck, the commander is exposed and struck.
    /// </summary>
    private sealed class GapExposesTheCommander : ITalesDomain
    {
        public string Id => "gap-exposes-the-commander";

        public string Description => "Test: a gap where a blow comes in exposes the commander.";

        public void Register(DomainRegistration domain)
        {
            domain.Hook(FormationHooks.Screen, "gap-exposes-the-commander.screen", "A gap where the blow comes in exposes the commander.", (_, query) =>
                query.Path[0].Strikeable ? null : query.Path.FirstOrDefault(step => step.Roles.Contains("commander") && step.Strikeable) is ScreenStep commander ? new ScreenAnswer(commander.Member) : null);
        }
    }

    /// <summary>A native-style domain that keeps blows on the front rank: the first strikeable holder in rank 0 on the path.</summary>
    private sealed class FrontRankFirst : ITalesDomain
    {
        public string Id => "front-rank-first";

        public string Description => "Test: blows fall on the front rank first.";

        public void Register(DomainRegistration domain)
        {
            domain.Hook(FormationHooks.Screen, "front-rank-first.screen", "The first strikeable holder in rank 0.", (_, query) =>
                query.Path.FirstOrDefault(step => step.Rank == 0 && step.Strikeable) is ScreenStep front ? new ScreenAnswer(front.Member) : null);
        }
    }
}
