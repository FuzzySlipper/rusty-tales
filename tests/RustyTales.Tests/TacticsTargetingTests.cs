using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// The tactics domain's third slice (target shapes and their selection, sight that
/// bodies block, hitscan and travelling shots) on the crawler's bone corridor and the
/// skirmish's cart ridge (<c>Fixtures/tactics</c>, in corridor.json, ridge.json and
/// tactics-rules/targeting.json).
/// </summary>
public sealed class TacticsTargetingTests
{
    private static string Fixtures => TacticsMovementTests.Fixtures;

    private static string Crawler => TacticsMovementTests.Crawler;

    private static string Skirmish => Path.Combine(Fixtures, "tactics-skirmish");

    private static string CorridorScript => CampaignTests.Script("tactics-corridor.script");

    private static string RidgeScript => CampaignTests.Script("tactics-ridge.script");

    [Fact]
    public void TheCorridorHasProjectilesAndAPressurePlate()
    {
        using TempModules scratch = new();
        Golden.Verify("tactics-corridor-play.txt", CliTranscript.Run(scratch.Root,
            ["play", "--campaign", Crawler, "--modules", Fixtures, "--seed", "1", "--script", CorridorScript]));
    }

    [Fact]
    public void TheRidgeHasLaneAndConeTargetingAndABodyBlockingAShot()
    {
        using TempModules scratch = new();
        Golden.Verify("tactics-ridge-play.txt", CliTranscript.Run(scratch.Root,
            ["module", "validate", Skirmish, "--modules", Fixtures],
            ["play", "--campaign", Skirmish, "--modules", Fixtures, "--seed", "1", "--script", RidgeScript]));
    }

    [Theory]
    [InlineData("corridor", "wait 400ms")]
    [InlineData("ridge", "wait 500ms")]
    public void ASaveTakenWithAShotInFlightResumesExactly(string fixture, string splitAfter)
    {
        (string campaign, string script) = fixture == "corridor" ? (Crawler, CorridorScript) : (Skirmish, RidgeScript);
        using TempModules scratch = new();
        string[] lines = File.ReadAllLines(script).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        int split = Array.IndexOf(lines, splitAfter) + 1;
        Assert.True(split > 0);
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);

        JsonElement whole = TacticsMovementTests.Play(scratch, "--campaign", campaign, "--seed", "1", "--script", script, "--save", "whole.json");
        TacticsMovementTests.Play(scratch, "--campaign", campaign, "--seed", "1", "--script", "first.script", "--save", "half.json");
        Assert.Contains("\"projectiles\"", File.ReadAllText(Path.Combine(scratch.Root, "half.json")), StringComparison.Ordinal);
        JsonElement resumed = TacticsMovementTests.Play(scratch, "--campaign", campaign, "--load", "half.json", "--script", "second.script", "--save", "resumed.json");

        List<string> resumedSteps = TacticsMovementTests.Steps(resumed);
        Assert.Equal(TacticsMovementTests.Steps(whole).TakeLast(resumedSteps.Count).ToList(), resumedSteps);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
    }

    [Theory]
    [InlineData("corridor")]
    [InlineData("ridge")]
    public void ShotsFlyTheSameHoweverTimeIsChunked(string fixture)
    {
        (string campaign, string script) = fixture == "corridor" ? (Crawler, CorridorScript) : (Skirmish, RidgeScript);
        string whole = TacticsMovementTests.Run(ms => [ms], script, campaign);
        Assert.Contains("strikes", whole, StringComparison.Ordinal);
        Assert.Equal(whole, TacticsMovementTests.Run(ms => Enumerable.Repeat(1, ms), script, campaign));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 30), script, campaign));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 60), script, campaign));
    }

    [Fact]
    public void AKnockbackThatCutsAStepShortComesInTheSameStepAsItsPush()
    {
        // The dart strikes the scuttler mid-step: the renderer gets the cut and the push together.
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Crawler);
        runner.Execute("interact", DeterministicRandom.Shared);
        List<PlayFact>? step = null;
        for (int ms = 0; ms < 1000 && step is null; ms += 20)
        {
            List<PlayFact> facts = runner.Advance(20, DeterministicRandom.Shared);
            if (facts.OfType<BodyCancelledFact>().Any(cut => cut.Reason == "knockback"))
            {
                step = facts;
            }
        }

        Assert.NotNull(step);
        int cut = step.FindIndex(fact => fact is BodyCancelledFact { Reason: "knockback" });
        BodyMotionFact push = Assert.IsType<BodyMotionFact>(step[cut + 1]);
        Assert.Equal(("knockback", ((BodyCancelledFact)step[cut]).Body), (push.Motion, push.Body));
        Assert.Equal(((BodyCancelledFact)step[cut]).AtMs, push.StartMs);
    }

    [Fact]
    public void AHitOnThePartyStrikesAFrontRankMemberAndRunsTheActionsHitOperations()
    {
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Crawler);
        runner.Execute("interact", DeterministicRandom.Shared);
        decimal? before = runner.State.Party[0].Tracks["hp"].Current;
        runner.Execute("act bone_bolt archer", DeterministicRandom.Shared);
        List<PlayFact> facts = runner.Advance(1200, DeterministicRandom.Shared);
        BodyHitFact hit = Assert.Single(facts.OfType<BodyHitFact>(), fact => fact.Struck == "party");
        // Shot 1 is the dart the scuttler's plate looses at 300 ms; the archer's bolt is shot 2.
        Assert.Equal(("Ada", "archer", (long?)2), (hit.Member, hit.ByBody, hit.Projectile));
        Assert.Equal(before - 3, runner.State.Party[0].Tracks["hp"].Current);
    }

    [Fact]
    public void TheSpatialWorldTracesALineToTheFirstWall()
    {
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Crawler);
        ISpatialWorld world = runner.Rules.Domains.World!.Open(new CampaignContext(runner, null, []));

        // Along the crypt's open lower row, then up through the wall between [2, 1] and [2, 0].
        SightLine open = world.Trace(new WorldPoint("tactics-crawler:crypt", 0, 1), new WorldPoint("tactics-crawler:crypt", 4, 1));
        Assert.False(open.Blocked);
        Assert.Equal([1, 2, 3, 4], open.Points.Select(point => (int)point.X));
        SightLine walled = world.Trace(new WorldPoint("tactics-crawler:crypt", 2, 1), new WorldPoint("tactics-crawler:crypt", 2, 0));
        Assert.True(walled.Blocked);
        Assert.Empty(walled.Points);
    }

    /// <summary>In cells, a hit on the party is shown in the cell before it, or on its own side of the wall it faces (#12637).</summary>
    [Fact]
    public void AHitOnThePartyIsShownBeforeTheWallItFaces()
    {
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Crawler);
        Definition crypt = runner.Rules.Find(DefinitionTypes.Area, "tactics-crawler:crypt", out _)!;
        Vector3 eye = new(2.5f, 0.6f, 1.5f);
        const float ahead = 1.2f, offWall = 0.15f;
        Assert.Equal(eye.X + ahead, TacticalFigures.StruckAt(runner, crypt, eye, Vector3.UnitX).X, 0.01f);
        Assert.Equal(1 + offWall, TacticalFigures.StruckAt(runner, crypt, eye, -Vector3.UnitZ).Z, 0.01f);
    }

    [Fact]
    public void ADiagonalShotMeetsTheCoverBesideItsCornerBeforeItsTarget()
    {
        // The squad, at [1, 2] facing north, shoots up and left at the lead in [0, 1]; the
        // line runs through the corner beside the cart in [1, 1], which takes the shot.
        using TempModules modules = new();
        CampaignRunner runner = OnRidge(modules, (1, 2), "north", ("cart", "cart", 1, 1), ("lead", "slinger", 0, 1));
        Assert.Single(runner.Execute("act aimed_shot 1 at lead", DeterministicRandom.Shared).OfType<ActionAimedFact>());
        BodyHitFact hit = Assert.Single(runner.Advance(800, DeterministicRandom.Shared).OfType<BodyHitFact>());
        Assert.Equal("cart", hit.Struck);
    }

    [Fact]
    public void CoverBesideADiagonalsCornerHidesBothWays()
    {
        using TempModules modules = new();
        CampaignRunner runner = OnRidge(modules, (1, 2), "north", ("hedge", "hedge", 1, 1), ("lead", "slinger", 0, 1));
        Assert.False(Assert.Single(runner.Execute("sight lead", DeterministicRandom.Shared).OfType<SightFact>()).Seen);
        Assert.False(Assert.Single(runner.Execute("sight lead squad", DeterministicRandom.Shared).OfType<SightFact>()).Seen);
    }

    [Fact]
    public void ATravellingShotReachesATargetALaneAdmitsBeyondItsRange()
    {
        // One cell ahead and two lanes out: the lane admits [1, 2] from [0, 0] facing east,
        // and the shot flies the two cells there although its range is one.
        using TempModules modules = new();
        CampaignRunner runner = OnRidge(modules, (0, 0), "east", [("lead", "slinger", 1, 2)],
            ("\"target\": { \"shape\": \"lane\", \"range\": 5, \"lanes\": 1, \"select\": \"centre\" }", "\"target\": { \"shape\": \"lane\", \"range\": 1, \"lanes\": 2, \"cell_ms\": 100 }"));
        Assert.Equal("lead", Assert.Single(runner.Execute("act aimed_shot 1", DeterministicRandom.Shared).OfType<ActionAimedFact>()).Target);
        List<PlayFact> facts = runner.Advance(1000, DeterministicRandom.Shared);
        Assert.Empty(facts.OfType<ProjectileStoppedFact>());
        BodyHitFact hit = Assert.Single(facts.OfType<BodyHitFact>());
        Assert.Equal(("lead", (long?)1), (hit.Struck, hit.Projectile));
    }

    /// <summary>The skirmish started on the ridge with the squad at <paramref name="at"/> and only <paramref name="bodies"/> besides it.</summary>
    private static CampaignRunner OnRidge(TempModules modules, (int X, int Y) at, string facing, params (string Id, string Body, int X, int Y)[] bodies) =>
        OnRidge(modules, at, facing, bodies, null);

    private static CampaignRunner OnRidge(TempModules modules, (int X, int Y) at, string facing, (string Id, string Body, int X, int Y)[] bodies, (string Find, string Replace)? targeting)
    {
        TacticsMovementTests.CopyFixtures(modules);
        if (targeting is (string find, string replace))
        {
            string rules = Path.Combine(modules.Root, "tactics-rules", "targeting.json");
            string text = File.ReadAllText(rules);
            Assert.Contains(find, text, StringComparison.Ordinal);
            File.WriteAllText(rules, text.Replace(find, replace, StringComparison.Ordinal));
        }

        string ridge = Path.Combine(modules.Root, "tactics-skirmish", "ridge.json");
        JsonArray definitions = JsonNode.Parse(File.ReadAllText(ridge))!.AsArray();
        definitions[0]!["entries"]!["crest"] = new JsonObject { ["at"] = new JsonArray(at.X, at.Y), ["facing"] = facing };
        JsonArray placed = [new JsonObject { ["id"] = "squad", ["body"] = "tactics-rules:firing_line", ["party"] = true }];
        foreach ((string id, string body, int x, int y) in bodies)
        {
            placed.Add(new JsonObject { ["id"] = id, ["body"] = $"tactics-rules:{body}", ["at"] = new JsonArray(x, y), ["facing"] = "east" });
        }

        definitions[1]!["bodies"] = placed;
        File.WriteAllText(ridge, definitions.ToJsonString());
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Path.Combine(modules.Root, "tactics-skirmish"), modules.Root);
        runner.Execute("interact", DeterministicRandom.Shared);
        return runner;
    }

    [Fact]
    public void AHookRegisteredInCSharpPicksTheTarget()
    {
        // A drill that always prefers the body farthest to the left of the line of fire.
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Skirmish, domains: TalesDomains.Build([new LeftFlankDrill()]));
        runner.Execute("interact", DeterministicRandom.Shared);
        TargetsFact targets = Assert.Single(runner.Execute("targets aimed_shot 1", DeterministicRandom.Shared).OfType<TargetsFact>());
        Assert.Equal("scout", targets.Chosen);
        ActionAimedFact aimed = Assert.Single(runner.Execute("act aimed_shot 1", DeterministicRandom.Shared).OfType<ActionAimedFact>());
        Assert.Equal("scout", aimed.Target);

        // Without it, the action's centre policy picks the lead.
        (_, CampaignRunner plain) = TacticsMovementTests.Start(Skirmish);
        plain.Execute("interact", DeterministicRandom.Shared);
        Assert.Equal("lead", Assert.Single(plain.Execute("targets aimed_shot 1", DeterministicRandom.Shared).OfType<TargetsFact>()).Chosen);
    }

    [Fact]
    public void AModulesScriptPicksTheTargetFromEachCandidatesPlace()
    {
        // The skirmish's script prefers a raider to the left of the line of fire, reading each
        // candidate's faction and side; the action's centre policy would pick the lead.
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string skirmish = Path.Combine(modules.Root, "tactics-skirmish");
        string manifest = Path.Combine(skirmish, "module.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"provenance\"", "\"scripts\": { \"files\": [\"scripts/aim.ts\"] },\n  \"provenance\"", StringComparison.Ordinal));
        modules.Write(Path.Combine("tactics-skirmish", "scripts", "aim.ts"), """
            hook("tactics.select_target", (query) => query.candidates.find((candidate) => candidate.faction === "raiders" && candidate.side < 0)?.body);
            """);
        modules.Write(Path.Combine("tactics-skirmish", "scripts", "out", "aim.js"), """
            "use strict";
            hook("tactics.select_target", function (query) {
                var left = query.candidates.filter(function (candidate) { return candidate.faction === "raiders" && candidate.side < 0 && candidate.ahead === 2 && candidate.x === 2 && candidate.y === 0; });
                return left.length > 0 ? left[0].body : undefined;
            });
            """);

        (_, CampaignRunner runner) = TacticsMovementTests.Start(skirmish, modules.Root);
        runner.Execute("interact", DeterministicRandom.Shared);
        TargetsFact targets = Assert.Single(runner.Execute("targets aimed_shot 1", DeterministicRandom.Shared).OfType<TargetsFact>());
        Assert.Equal("scout", targets.Chosen);
        Assert.Equal("scout", Assert.Single(runner.Execute("act aimed_shot 1", DeterministicRandom.Shared).OfType<ActionAimedFact>()).Target);
    }

    [Theory]
    [InlineData("\"target\": { \"shape\": \"line\", \"range\": 6, \"cell_ms\": 100 }", "\"target\": { \"shape\": \"line\", \"range\": 0, \"cell_ms\": 100 }", "target.range is at least 1")]
    [InlineData("\"target\": { \"shape\": \"line\", \"range\": 6, \"cell_ms\": 100 }", "\"target\": { \"shape\": \"cone\", \"range\": 6, \"lanes\": 2 }", "lanes is for the lane and area shapes only")]
    [InlineData("\"target\": { \"shape\": \"line\", \"range\": 6, \"cell_ms\": 100 },", "", "on_hit runs when the action's shot strikes a body, so it needs a target")]
    public void TargetsAreCheckedWhenTheyRead(string find, string replace, string expected)
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string targeting = Path.Combine(modules.Root, "tactics-rules", "targeting.json");
        string text = File.ReadAllText(targeting);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(targeting, text.Replace(find, replace, StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Contains(expected, TacticsMovementTests.Report(set), StringComparison.Ordinal);
    }

    [Fact]
    public void ABodyCantBeCalledTarget()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string corridor = Path.Combine(modules.Root, "tactics-crawler", "corridor.json");
        File.WriteAllText(corridor, File.ReadAllText(corridor).Replace("\"id\": \"scuttler\"", "\"id\": \"target\"", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Contains("names the body a hit struck", TacticsMovementTests.Report(set), StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaDescribesTargetsShotsAndWhatBodiesBlock()
    {
        string timed = Schema("timed_action");
        Assert.Contains("target (optional)", timed, StringComparison.Ordinal);
        Assert.Contains("on_hit (optional)", timed, StringComparison.Ordinal);
        Assert.Contains("blocks (optional)", Schema("body"), StringComparison.Ordinal);
        string events = Schema("events");
        Assert.Contains("projectile:", events, StringComparison.Ordinal);
        string domains = Schema("domains");
        Assert.Contains("tactics.select_target", Schema("scripts"), StringComparison.Ordinal);
        Assert.Contains("tactics.fly", domains, StringComparison.Ordinal);
    }

    private static string Schema(string topic)
    {
        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", topic], output, Rules.RepositoryRoot));
        return output.ToString();
    }

    /// <summary>A native-style domain that answers the selection hook in C#: the candidate farthest to the left.</summary>
    private sealed class LeftFlankDrill : ITalesDomain
    {
        public string Id => "left-flank-drill";

        public string Description => "Test drill: aim at the body farthest to the left of the line of fire.";

        public void Register(DomainRegistration domain) =>
            domain.Hook(TacticsHooks.SelectTarget, "left-flank.select", "The candidate farthest to the left.", (_, query) =>
                new SelectTargetAnswer(query.Candidates.OrderBy(candidate => candidate.Side).First().Body));
    }
}
