using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Characters;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// The tactics domain's party formation (Den tasks 11558 and 11581): a board of local grid
/// coordinates turned with the party's facing, blows and reach cast through it as lines, a
/// draft apart from the committed formation, and a timed re-forming, on the crawler's two rows
/// and the skirmish's square in <c>Fixtures/tactics</c>.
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

    [Fact]
    public void AMonsterGroupIsStruckThroughItsOwnBoardTurnedByItsFacing()
    {
        using TempModules scratch = new();
        TacticsMovementTests.CopyFixtures(scratch);
        string campaign = Path.Combine(scratch.Root, "tactics-skirmish");
        StartInTheYard(campaign, "wedge_yard");
        Golden.Verify("tactics-skirmish-wedge.txt", CliTranscript.Run(scratch.Root,
            ["play", "--campaign", campaign, "--modules", ".", "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--seed", "1", "--script", CampaignTests.Script("tactics-skirmish-wedge.script")]));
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
    [InlineData(Facing.North)]
    [InlineData(Facing.East)]
    [InlineData(Facing.South)]
    [InlineData(Facing.West)]
    public void LocalAndWorldConvertBothWaysAtEveryFacing(Facing facing)
    {
        BoardFrame frame = new(5, 7, facing, 3);
        (int aheadX, int aheadY) = Facings.Step(facing);
        (int rightX, int rightY) = Facings.Step(Facings.Turn(facing, 1));

        // Local ahead (0, -1) and right (1, 0) land a third of a cell from the cell centre, the way the body faces and to its right.
        Assert.Equal(new BoardPoint(5 + aheadX / 3m, 7 + aheadY / 3m), frame.ToWorld(new BoardPoint(0, -1)));
        Assert.Equal(new BoardPoint(5 + rightX / 3m, 7 + rightY / 3m), frame.ToWorld(new BoardPoint(1, 0)));
        Assert.Equal(new BoardPoint(5, 7), frame.ToWorld(new BoardPoint(0, 0)));

        // World to local undoes local to world, and a neighbouring cell is three positions away along its direction.
        foreach (BoardPoint local in new BoardPoint[] { new(-1, 1), new(-1, 0), new(1, 1), new(2, -3) })
        {
            Assert.Equal(local, frame.ToLocal(frame.ToWorld(local)));
        }

        Assert.Equal(new BoardPoint(0, -3), frame.ToLocal(new BoardPoint(5 + aheadX, 7 + aheadY)));
        Assert.Equal(new BoardPoint(3, 0), frame.ToLocal(new BoardPoint(5 + rightX, 7 + rightY)));
    }

    [Fact]
    public void AGroupFacingSouthHasItsOneOneMemberToTheNorthWest()
    {
        // Patch's example: (1, 1) is to the right and behind; facing south, that is west and north.
        BoardFrame frame = new(4, 4, Facing.South, 3);
        BoardPoint world = frame.ToWorld(new BoardPoint(1, 1));
        Assert.True(world.X < 4 && world.Y < 4);
        Assert.Equal(new BoardPoint(4 - 1 / 3m, 4 - 1 / 3m), world);
    }

    [Theory]
    [InlineData(0, -3, "0,-1 0,0 0,1")]
    [InlineData(3, -3, "1,-1 1,0 0,-1 0,0 0,1 -1,0 -1,1")]
    [InlineData(6, 0, "1,0 0,0 -1,0")]
    [InlineData(0, 6, "0,1 0,0 0,-1")]
    [InlineData(-3, 3, "-1,1 -1,0 0,1 0,0 0,-1 1,0 1,-1")]
    [InlineData(-3, -6, "-1,-1 0,-1 0,0 0,1 1,1")]
    [InlineData(0, 0, "0,-1 0,0 0,1")]
    public void ABlowIsALineFromWhereItComesThroughTheBoardsCentre(int fromX, int fromY, string onLine)
    {
        // The square's nine positions, from a neighbouring cell (3 positions to a cell), a cell
        // farther, a knight's move (where the line runs exactly between two positions, both, the
        // nearer first), and from the group's own cell (straight ahead). A diagonal through the
        // positions' corners crosses the two beside each corner before the one beyond.
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Skirmish);
        FormationShape shape = Shape(runner);
        IReadOnlyList<(int Index, bool OnLine)> path = BoardCast.Cast(shape.Cells, new BoardPoint(fromX, fromY), new BoardPoint(0, 0));
        Assert.Equal(onLine, string.Join(" ", path.Where(step => step.OnLine).Select(step => shape.Positions[step.Index].Key)));
        Assert.Equal(9, path.Count);
    }

    [Fact]
    public void ASourceBetweenPositionsIsKeptExactAcrossBoardsOfDifferentPitch()
    {
        // The attacker's board reaches 2 (five to a cell), the defender's 1 (three to a cell). The
        // striking member at local -1,0 stands at world -0.2,-1: -0.6,-3 on the defender's board.
        // The true line to the centre stays between x -0.3 and -0.1 through the front line, so it
        // crosses 0,-1 and never -1,-1, which a source rounded to -1,-3 would cross first.
        BoardFrame attacker = new(0, -1, Facing.North, 5);
        BoardFrame defender = new(0, 0, Facing.North, 3);
        BoardPoint world = attacker.ToWorld(new BoardPoint(-1, 0));
        Assert.Equal(new BoardPoint(-0.2m, -1), world);
        BoardPoint local = defender.ToLocal(world);
        Assert.Equal(new BoardPoint(-0.6m, -3), local);

        List<(int X, int Y)> cells = [(-1, -1), (0, -1), (-1, 0), (0, 0), (1, 1)];
        IReadOnlyList<(int Index, bool OnLine)> path = BoardCast.Cast(cells, local, new BoardPoint(0, 0));
        Assert.Equal([(0, -1), (0, 0), (-1, -1), (1, 1), (-1, 0)], path.Select(step => cells[step.Index]).ToArray());
        Assert.Equal([true, true, false, false, false], path.Select(step => step.OnLine).ToArray());
    }

    [Fact]
    public void WhenTheLineMissesEveryPositionTheNearestToItComeFirst()
    {
        // Two positions either side of the centre line: a blow from straight ahead crosses neither,
        // and goes to the left one (equally near the line and the blow, then lower x).
        List<(int X, int Y)> cells = [(1, 0), (-1, 0), (0, 2)];
        IReadOnlyList<(int Index, bool OnLine)> path = BoardCast.Cast(cells, new BoardPoint(0, -5), new BoardPoint(0, 0));
        Assert.Equal([(0, 2), (-1, 0), (1, 0)], path.Select(step => cells[step.Index]).ToArray());
        Assert.Equal([true, false, false], path.Select(step => step.OnLine).ToArray());
    }

    [Theory]
    [InlineData(false, "Hale")]
    [InlineData(true, "Rook")]
    public void ACSharpHookOverTheCastExposesTheCommanderThroughAGap(bool hooked, string struck)
    {
        // The brute a knight's move off (one west, two north) cudgels the square: its line comes in
        // between the empty front left and Hale's front center, the empty one first. The cast passes
        // the gap and strikes Hale; a product's own rule over the cast, from its own domain, can
        // expose the commander instead.
        string yard = InTheKnightsYard(out TempModules modules);
        using (modules)
        {
            (_, CampaignRunner runner) = TacticsMovementTests.Start(yard, modules.Root, domains: hooked ? TalesDomains.Build([new GapExposesTheCommander()]) : null);
            Assert.Equal(struck, Cudgel(runner));

            // With the commander down, the hook has nobody to expose and the cast's own answer stands.
            runner.State.Party.Single(member => member.Name == "Rook").Tracks["hp"].Current = 0;
            Assert.Equal("Hale", Cudgel(runner));
        }
    }

    [Fact]
    public void AModulesScriptAnswersTheScreenFromTheCastsPath()
    {
        string skirmish = InTheKnightsYard(out TempModules modules);
        using (modules)
        {
            string manifest = Path.Combine(skirmish, "module.json");
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"provenance\"", "\"scripts\": { \"files\": [\"scripts/gap.ts\"] },\n  \"provenance\"", StringComparison.Ordinal));
            modules.Write(Path.Combine("tactics-skirmish", "scripts", "gap.ts"), """
                hook("tactics.screen", (query) => query.path[0].strikeable ? undefined : query.path.find((step) => step.roles.includes("commander") && step.strikeable)?.member);
                """);
            modules.Write(Path.Combine("tactics-skirmish", "scripts", "out", "gap.js"), """
                "use strict";
                hook("tactics.screen", function (query) {
                    if (query.path[0].strikeable || !query.path[0].on_line || query.from.y !== -6) { return undefined; }
                    var commander = query.path.filter(function (step) { return step.roles.indexOf("commander") >= 0 && step.strikeable && step.at.x === 0 && step.world.x === 2; });
                    return commander.length > 0 ? commander[0].member : undefined;
                });
                """);

            (_, CampaignRunner runner) = TacticsMovementTests.Start(skirmish, modules.Root);
            Assert.Equal("Rook", Cudgel(runner));
            Assert.Equal("Hale", StruckFrom(runner, 0, -1));
        }
    }

    [Theory]
    [InlineData(false, false, "Ada")]
    [InlineData(true, false, "Brom")]
    [InlineData(true, true, "Ada")]
    public void AHitOnThePartyStrikesWhomTheLineFromWhereItComesReaches(bool reformed, bool hooked, string struck)
    {
        // The corridor's archer shoots straight down the party's centre line, x 0, between Ada
        // (-1,0) and Brom (1,0): it crosses nobody, and strikes the nearest the line and the shot,
        // the lower x first: Ada. With Ada moved back to -1,1, Brom is nearer; a hook that keeps
        // blows on the board's left file strikes Ada there instead.
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Crawler, domains: hooked ? TalesDomains.Build([new LeftFileFirst()]) : null);
        runner.Execute("interact", DeterministicRandom.Shared);
        if (reformed)
        {
            runner.Execute("formation place ada -1,1", DeterministicRandom.Shared);
            runner.Execute("formation execute", DeterministicRandom.Shared);
            Assert.Contains(runner.Advance(1000, DeterministicRandom.Shared).OfType<FormationChangeFact>(), change => change.Status == "done");
        }

        runner.Execute("act bone_bolt archer", DeterministicRandom.Shared);
        BodyHitFact hit = Assert.Single(runner.Advance(1200, DeterministicRandom.Shared).OfType<BodyHitFact>(), fact => fact.Struck == "party");
        Assert.Equal(struck, hit.Member);
        Assert.Equal(runner.State.Party.Single(member => member.Name == struck).Id, hit.MemberId);
    }

    [Fact]
    public void ReorderingThePartyMovesNobodyInTheFormationDraftOrChange()
    {
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Skirmish);
        string Places(FormationFact fact) => string.Join(", ", fact.Places.Select(place => $"{place.Label} {place.MemberName ?? "-"}"));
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
    public void SameNamedMembersKeepTheirOwnFormationAndTimedActionsAcrossReload()
    {
        (ModuleSet set, CampaignRunner runner) = TacticsMovementTests.Start(Skirmish);
        Character hale = runner.State.Party.Single(member => member.Name == "Hale");
        Character pike = runner.State.Party.Single(member => member.Name == "Pike");
        hale.Name = "Twin";
        pike.Name = "Twin";
        FormationState formation = runner.State.Domains.Get(TacticsFormations.Section);
        string haleStart = formation.Committed[hale.Id];
        string pikeStart = formation.Committed[pike.Id];
        Assert.NotEqual(haleStart, pikeStart);

        Assert.Contains(runner.Execute("formation place Twin front-right", DeterministicRandom.Shared), fact => fact is RefusedFact refused && refused.Reason.Contains("more than one", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.Execute($"formation place {hale.Id} front-right", DeterministicRandom.Shared), fact => fact is RefusedFact);
        runner.Execute("reorder 1 2", DeterministicRandom.Shared);
        Assert.Equal(haleStart, formation.Committed[hale.Id]);
        Assert.Equal(pikeStart, formation.Committed[pike.Id]);

        string save = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(save), "same-name-formation.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loaded);
        CampaignRunner reloaded = new(set.Rules!, loaded);
        FormationState loadedFormation = loaded.Domains.Get(TacticsFormations.Section);
        Assert.Equal(haleStart, loadedFormation.Committed[hale.Id]);
        Assert.Equal(pikeStart, loadedFormation.Committed[pike.Id]);
        List<PlayFact> started = reloaded.Execute("formation execute", DeterministicRandom.Shared);
        Assert.DoesNotContain(started, fact => fact is RefusedFact);
        string[] actors = started.OfType<ActionPhaseFact>().Select(fact => fact.Actor).ToArray();
        Assert.Contains(hale.Id, actors);
        Assert.Contains(pike.Id, actors);

        string midChange = SaveFile.ToJson(reloaded.State, set);
        CampaignState? resumedState = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(midChange), "same-name-reform.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(resumedState);
        CampaignRunner resumed = new(set.Rules!, resumedState);
        Assert.Contains(resumed.Advance(1000, DeterministicRandom.Shared).OfType<FormationChangeFact>(), fact => fact.Status == "done");
        FormationState resumedFormation = resumedState.Domains.Get(TacticsFormations.Section);
        Assert.Equal(pikeStart, resumedFormation.Committed[hale.Id]);
        Assert.Equal(haleStart, resumedFormation.Committed[pike.Id]);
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
        definitions.Add(JsonNode.Parse("""{ "type": "event", "id": "join_pike", "kind": "join", "character": "pike", "next": "join_rook" }"""));
        definitions.Add(JsonNode.Parse("""{ "type": "event", "id": "join_rook", "kind": "join", "character": "rook" }"""));
        File.WriteAllText(campaignFile, definitions.ToJsonString());
        (_, CampaignRunner runner) = TacticsMovementTests.Start(skirmish, modules.Root);

        // Before any command, every recruit's position is saved, and the projection reads the same.
        Assert.Equal(["Hale", "Pike", "Rook"], runner.State.Party.Select(member => member.Name).ToArray());
        FormationState state = runner.State.Domains.Get(TacticsFormations.Section);
        string hale = runner.State.Party.Single(member => member.Name == "Hale").Id;
        string pike = runner.State.Party.Single(member => member.Name == "Pike").Id;
        string rook = runner.State.Party.Single(member => member.Name == "Rook").Id;
        Assert.Equal(
            new SortedDictionary<string, string>(StringComparer.Ordinal) { [hale] = "0,-1", [pike] = "1,-1", [rook] = "0,0" },
            state.Committed);
        Assert.Equal(1, runner.FormationRow(runner.State.Party[2]));

        // A reorder as the first command moves nobody: Rook keeps the fixed commander's place.
        runner.Execute("reorder 1 3", DeterministicRandom.Shared);
        Assert.Equal("0,0", state.Committed[rook]);
        Assert.Equal("1,-1", state.Committed[pike]);
        Assert.Equal(1, runner.FormationRow(runner.State.Party.Single(member => member.Name == "Rook")));
    }

    [Fact]
    public void AnApproachWhoseLineCrossesNoPositionIsExposedThoughSomeoneNearItIsStruck()
    {
        // The rows' positions stand either side of the centre line x 0: a blow from straight
        // ahead crosses none of them, so that approach is exposed, while the holder nearest the
        // line is still the one struck. A blow from the front-right diagonal enters at 1,0, held.
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Crawler);
        FormationFact fact = Assert.Single(runner.Execute("formation", DeterministicRandom.Shared).OfType<FormationFact>());
        FormationFact.Approach ahead = fact.Coverage.Single(approach => approach is { X: 0, Y: -1 });
        Assert.True(ahead.Exposed);
        Assert.Equal("Ada", ahead.MemberName);
        FormationFact.Approach diagonal = fact.Coverage.Single(approach => approach is { X: 1, Y: -1 });
        Assert.False(diagonal.Exposed);
    }

    [Fact]
    public void TheCastPassesAMemberWhoCantBeStruckAndReachesPastThem()
    {
        // Brom behind Ada at -1,1: a blow from straight ahead crosses nobody on the line x 0 and
        // strikes Ada, the nearest the line and the blow, and Brom can't reach past her. The rows'
        // strikeable is made stricter than the defeated rule (hp 0 or less): self.hp > 5.
        using TempModules modules = new();
        string crawler = TacticsMovementTests.CopyFixtures(modules);
        string formations = Path.Combine(modules.Root, "tactics-rules", "formations.json");
        string text = File.ReadAllText(formations);
        Assert.Contains("\"change\": \"reform\",\n    \"strikeable\": \"self.hp > 0\"", text, StringComparison.Ordinal);
        File.WriteAllText(formations, text.Replace("\"change\": \"reform\",\n    \"strikeable\": \"self.hp > 0\"", "\"change\": \"reform\",\n    \"strikeable\": \"self.hp > 5\"", StringComparison.Ordinal));
        (_, CampaignRunner runner) = TacticsMovementTests.Start(crawler, modules.Root);
        runner.Execute("formation place brom back-left", DeterministicRandom.Shared);
        runner.Execute("formation execute", DeterministicRandom.Shared);
        runner.Advance(1000, DeterministicRandom.Shared);
        Character ada = runner.State.Party[0];
        Character brom = runner.State.Party[1];
        Assert.Equal("Ada", StruckFrom(runner, 0, -1));
        Assert.Equal(1, runner.FormationDepth(brom));

        // At 3 hit points Ada is still in the fight, but the strikeable passes her over.
        ada.Tracks["hp"].Current = 3;
        Assert.False(DefeatedRule.Holds(runner.Rules, ada));
        Assert.Equal("Brom", StruckFrom(runner, 0, -1));
        Assert.Equal(0, runner.FormationDepth(brom));

        // At 0 she is out of the fight, and passed over as well.
        ada.Tracks["hp"].Current = 0;
        Assert.True(DefeatedRule.Holds(runner.Rules, ada));
        Assert.Equal("Brom", StruckFrom(runner, 0, -1));
        Assert.Equal(0, runner.FormationDepth(brom));

        // Healed past the strikeable, outside any fight, she stands in the way again.
        ada.Tracks["hp"].Current = 20;
        Assert.Equal("Ada", StruckFrom(runner, 0, -1));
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
        Assert.Null(runner.FormationRow(runner.State.Party[1]));
        Assert.Null(runner.FormationDepth(runner.State.Party[1]));
        Assert.DoesNotContain(runner.Execute("act bash brom", DeterministicRandom.Shared), fact => fact is RefusedFact);
    }

    [Fact]
    public void ABrokenFormationIsReportedWhereItIsWritten()
    {
        using TempModules modules = new();
        string crawler = TacticsMovementTests.CopyFixtures(modules);
        string formations = Path.Combine(modules.Root, "tactics-rules", "formations.json");
        File.WriteAllText(formations, File.ReadAllText(formations)
            .Replace("""{ "at": [1, 1], "label": "back-right" }""", """{ "at": [1, 0], "label": "back-right" }""", StringComparison.Ordinal)
            .Replace("\"label\": \"rear-center\"", "\"label\": \"0,1\"", StringComparison.Ordinal)
            .Replace("\"label\": \"rear-right\"", "\"label\": \"rear-left\"", StringComparison.Ordinal)
            .Replace("\"fill\": [[0, -1],", "\"fill\": [[5, 5],", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(crawler, [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        string report = TacticsMovementTests.Report(set);
        Assert.Contains("formation.positions $[1].positions[3].at: Another position already stands at 1,0.", report, StringComparison.Ordinal);
        Assert.Contains("formation.positions $[2].positions[7].label: A label is one word that doesn't read as a coordinate x,y", report, StringComparison.Ordinal);
        Assert.Contains("formation.positions $[2].positions[8].label: positions[6] already has the label 'rear-left'", report, StringComparison.Ordinal);
        Assert.Contains("formation.positions $[2].fill[0]: The formation has no position at 5,5", report, StringComparison.Ordinal);
    }

    private static FormationShape Shape(CampaignRunner runner) =>
        FormationShape.Read(runner.Rules, runner.Rules.Reference(runner.State.Campaign, "$.formation"));

    /// <summary>Starts <paramref name="campaign"/> (a copy) in <paramref name="area"/>, at its gate.</summary>
    internal static void StartInTheYard(string campaign, string area = "yard")
    {
        string file = Path.Combine(campaign, "campaign.json");
        JsonArray definitions = JsonNode.Parse(File.ReadAllText(file))!.AsArray();
        JsonObject definition = definitions.OfType<JsonObject>().Single(entry => (string?)entry["type"] == "campaign");
        definition["start"] = new JsonObject { ["area"] = area, ["entry"] = "gate" };
        File.WriteAllText(file, definitions.ToJsonString());
    }

    /// <summary>Who a blow from the neighbouring cell in local direction (<paramref name="x"/>, <paramref name="y"/>) strikes, as the formation command reports it.</summary>
    private static string? StruckFrom(CampaignRunner runner, int x, int y)
    {
        FormationFact fact = Assert.Single(runner.Execute("formation", DeterministicRandom.Shared).OfType<FormationFact>());
        return fact.Coverage.Single(approach => approach.X == x && approach.Y == y).MemberName;
    }

    /// <summary>A copy of the skirmish starting in its yard, with the brute a knight's move off the party: one cell west and two north, facing south.</summary>
    private static string InTheKnightsYard(out TempModules modules)
    {
        modules = new TempModules();
        TacticsMovementTests.CopyFixtures(modules);
        string skirmish = Path.Combine(modules.Root, "tactics-skirmish");
        StartInTheYard(skirmish);
        string yard = Path.Combine(skirmish, "yard.json");
        File.WriteAllText(yard, File.ReadAllText(yard).Replace("\"at\": [2, 0]", "\"at\": [1, 0]", StringComparison.Ordinal));
        return skirmish;
    }

    /// <summary>The brute cudgels the party; who it strikes.</summary>
    private static string? Cudgel(CampaignRunner runner)
    {
        Assert.DoesNotContain(runner.Execute("act cudgel brute", DeterministicRandom.Shared), fact => fact is RefusedFact);
        BodyHitFact hit = Assert.Single(runner.Advance(500, DeterministicRandom.Shared).OfType<BodyHitFact>());
        return hit.Member;
    }

    /// <summary>
    /// A product's own screening rule as a native-style domain answering tactics.screen over the cast: when the
    /// position a blow comes in at holds nobody who can be struck, the commander is exposed and struck.
    /// </summary>
    private sealed class GapExposesTheCommander : ITalesDomain
    {
        public string Id => "gap-exposes-the-commander";

        public string Description => "Test: a gap where a blow comes in exposes the commander.";

        public void Register(DomainRegistration domain)
        {
            domain.Hook(FormationHooks.Screen, "gap-exposes-the-commander.screen", "A gap where the blow comes in exposes the commander.", (_, query) =>
                query.Path[0].Strikeable || !query.Path[0].OnLine ? null : query.Path.FirstOrDefault(step => step.Roles.Contains("commander") && step.Strikeable) is ScreenStep commander ? new ScreenAnswer(commander.Member) : null);
        }
    }

    /// <summary>A native-style domain that keeps blows on the board's left file: the first strikeable holder at x below 0 on the path.</summary>
    private sealed class LeftFileFirst : ITalesDomain
    {
        public string Id => "left-file-first";

        public string Description => "Test: blows fall on the left file first.";

        public void Register(DomainRegistration domain)
        {
            domain.Hook(FormationHooks.Screen, "left-file-first.screen", "The first strikeable holder at x below 0.", (_, query) =>
                query.Path.FirstOrDefault(step => step.At.X < 0 && step.Strikeable) is ScreenStep front ? new ScreenAnswer(front.Member) : null);
        }
    }
}
