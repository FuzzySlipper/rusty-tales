using System.Text;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// The tactics domain's first slice (timed movement, reservations, facing and
/// cell slots) on the crawler fixture in <c>Fixtures/tactics</c>.
/// </summary>
public sealed class TacticsMovementTests
{
    internal static string Fixtures => Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "tactics");

    internal static string Crawler => Path.Combine(Fixtures, "tactics-crawler");

    internal static string CrawlerScript => CampaignTests.Script("tactics-crawler.script");

    [Fact]
    public void TheCrawlerStepsTurnsDodgesContestsAndIsKnockedBack()
    {
        using TempModules scratch = new();
        Golden.Verify("tactics-crawler-play.txt", CliTranscript.Run(scratch.Root,
            ["module", "validate", Crawler, "--modules", Fixtures],
            ["play", "--campaign", Crawler, "--modules", Fixtures, "--seed", "1", "--script", CrawlerScript]));
    }

    [Fact]
    public void ASaveTakenMidMoveResumesExactly()
    {
        using TempModules scratch = new();
        string[] lines = File.ReadAllLines(CrawlerScript).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();

        // Split after the party's second step starts (400-800 ms): the party, the rat and the
        // guard are mid-motion, the skeleton waits for a cell, and the knockback is still to come.
        int split = Array.FindIndex(lines, line => line == "strafe right") + 2;
        Assert.Equal("forward", lines[split - 1]);
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);

        JsonElement whole = Play(scratch, "--campaign", Crawler, "--seed", "1", "--script", CrawlerScript, "--save", "whole.json");
        Play(scratch, "--campaign", Crawler, "--seed", "1", "--script", "first.script", "--save", "half.json");
        string half = File.ReadAllText(Path.Combine(scratch.Root, "half.json"));
        Assert.Contains("\"motion\"", half, StringComparison.Ordinal);
        Assert.Contains("\"wait\"", half, StringComparison.Ordinal);
        JsonElement resumed = Play(scratch, "--campaign", Crawler, "--load", "half.json", "--script", "second.script", "--save", "resumed.json");

        List<string> resumedSteps = Steps(resumed);
        Assert.Equal(Steps(whole).TakeLast(resumedSteps.Count).ToList(), resumedSteps);
        Assert.Contains("knocked back", string.Join("\n", resumedSteps), StringComparison.Ordinal);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
    }

    [Fact]
    public void BodiesMoveTheSameHoweverTimeIsChunked()
    {
        string whole = Run(ms => [ms]);
        Assert.Contains("knocked back", whole, StringComparison.Ordinal);
        Assert.Equal(whole, Run(ms => Enumerable.Repeat(1, ms)));
        Assert.Equal(whole, Run(ms => Frames(ms, 30)));
        Assert.Equal(whole, Run(ms => Frames(ms, 60)));
    }

    /// <summary>Whole host frames at <paramref name="hertz"/>, then what is left under one: the host's chunks, not the script's.</summary>
    internal static IEnumerable<int> Frames(int ms, int hertz)
    {
        HostSteps host = new();
        int fed = 0;
        while (ms - fed >= 1000 / hertz + 1)
        {
            int chunk = host.Milliseconds(1, 1.0 / hertz);
            fed += chunk;
            yield return chunk;
        }

        if (ms > fed)
        {
            yield return ms - fed;
        }
    }

    [Fact]
    public void AStepWhoseWayClosesIsCutShortAndTheBodyStaysPut()
    {
        // The guard's first step crosses a locked door that starts open; it shuts mid-step.
        using TempModules modules = new();
        string crawler = CopyFixtures(modules);
        string crypt = Path.Combine(crawler, "crypt.json");
        File.WriteAllText(crypt, File.ReadAllText(crypt)
            .Replace("\"+  +  +--+  +  +  +\"", "\"+  +  +--+  +DD+  +\"", StringComparison.Ordinal)
            .Replace("\"cells\": [", "\"doors\": [ { \"id\": \"grate\", \"at\": [4, 0], \"facing\": \"south\", \"locked\": true, \"event\": \"gust\" } ],\n    \"cells\": [", StringComparison.Ordinal));
        (_, CampaignRunner runner) = Start(crawler, modules.Root);
        string grate = runner.State.EdgeKey(runner.State.Area, new AreaEdge(4, 0, Facing.South));
        runner.State.OpenedDoors.Add(grate);
        runner.Execute("wait 20ms", DeterministicRandom.Shared);
        TacticalBody guard = TacticsDomain.StateOf(runner.State.Domains).Areas["tactics-crawler:crypt"]["guard"];
        Assert.Equal(("step", 4, 1), (guard.Motion!.Kind, guard.Motion.X, guard.Motion.Y));

        runner.State.OpenedDoors.Remove(grate);
        List<PlayFact> facts = runner.Execute("wait 20ms", DeterministicRandom.Shared);
        BodyCancelledFact cut = Assert.Single(facts.OfType<BodyCancelledFact>());
        Assert.Equal(("guard", "blocked", 40L), (cut.Body, cut.Reason, cut.AtMs));
        Assert.Null(guard.Motion);
        Assert.Equal((4, 0), (guard.X, guard.Y));
    }

    [Fact]
    public void AnEventRightAfterLoadingHappensWhenItWouldHaveWithoutTheLoad()
    {
        // An interactable cell knocks the skeleton back: the first command after loading runs it.
        using TempModules modules = new();
        string crawler = CopyFixtures(modules);
        string crypt = Path.Combine(crawler, "crypt.json");
        File.WriteAllText(crypt, File.ReadAllText(crypt).Replace(
            "{ \"at\": [2, 0], \"event\": \"gust\" },",
            "{ \"at\": [2, 0], \"event\": \"gust\" },\n      { \"at\": [1, 0], \"interact\": true, \"event\": \"gust\" },",
            StringComparison.Ordinal));
        File.WriteAllLines(Path.Combine(modules.Root, "whole.script"), ["forward", "wait 400ms", "interact"]);
        File.WriteAllLines(Path.Combine(modules.Root, "first.script"), ["forward", "wait 400ms"]);
        File.WriteAllLines(Path.Combine(modules.Root, "second.script"), ["interact"]);

        JsonElement whole = PlayIn(modules, "--campaign", crawler, "--seed", "1", "--script", "whole.script");
        PlayIn(modules, "--campaign", crawler, "--seed", "1", "--script", "first.script", "--save", "half.json");
        JsonElement resumed = PlayIn(modules, "--campaign", crawler, "--load", "half.json", "--script", "second.script");

        string last = Steps(whole)[^1];
        Assert.Contains("\"start_ms\":400", last.Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal(last, Steps(resumed)[^1]);
    }

    [Fact]
    public void ABodyNeverSharesACellItDoesntFitAndThePartyDisplacesOne()
    {
        // The guard starts where the party enters, and the interactable cell next to it teleports the party back.
        using TempModules modules = new();
        string crawler = CopyFixtures(modules);
        string crypt = Path.Combine(crawler, "crypt.json");
        File.WriteAllText(crypt, File.ReadAllText(crypt)
            .Replace("\"at\": [4, 0], \"facing\": \"south\", \"route\": [[4, 0], [4, 1], [5, 1], [5, 0]]", "\"at\": [0, 0], \"facing\": \"south\"", StringComparison.Ordinal)
            .Replace("{ \"at\": [2, 0], \"event\": \"gust\" },", "{ \"at\": [2, 0], \"event\": \"gust\" },\n      { \"at\": [1, 0], \"interact\": true, \"event\": \"home\" },", StringComparison.Ordinal)
            .Replace("\"type\": \"tactics\",", "\"type\": \"event\", \"id\": \"home\", \"kind\": \"teleport\", \"area\": \"crypt\", \"entry\": \"stairs\" },\n  {\n    \"type\": \"tactics\",", StringComparison.Ordinal));
        (_, CampaignRunner runner) = Start(crawler, modules.Root);

        // The party holds [0, 0], so the guard waits to be placed.
        runner.Execute("wait 20ms", DeterministicRandom.Shared);
        SortedDictionary<string, TacticalBody> bodies = TacticsDomain.StateOf(runner.State.Domains).Areas["tactics-crawler:crypt"];
        Assert.False(bodies.ContainsKey("guard"));
        Assert.Equal((0, 0), (bodies["party"].X, bodies["party"].Y));

        // Once the party steps away, the guard takes its place.
        runner.Execute("forward", DeterministicRandom.Shared);
        runner.Execute("wait 420ms", DeterministicRandom.Shared);
        Assert.Equal((0, 0), (bodies["guard"].X, bodies["guard"].Y));

        // The party is teleported back onto the guard's cell: the guard is pushed aside, never overlapped.
        List<PlayFact> facts = [.. runner.Execute("interact", DeterministicRandom.Shared), .. runner.Execute("wait 20ms", DeterministicRandom.Shared)];
        BodyMotionFact pushed = Assert.Single(facts.OfType<BodyMotionFact>(), fact => fact.Motion == "displaced");
        Assert.Equal(("guard", 1, 0), (pushed.Body, pushed.To.X, pushed.To.Y));
        Assert.Equal((0, 0), (bodies["party"].X, bodies["party"].Y));
        Assert.Equal(4, bodies["party"].Slots.Count);
        Assert.Equal((1, 0), (bodies["guard"].X, bodies["guard"].Y));
    }

    [Fact]
    public void TacticsDefinitionsAreCheckedWhenTheyRead()
    {
        using TempModules modules = new();
        string crawler = CopyFixtures(modules);
        File.WriteAllText(Path.Combine(modules.Root, "tactics-rules", "bad.json"), """
            [
              { "type": "slot_layout", "id": "odd", "name": "Odd", "slots": [ { "id": "a", "x": 0.9, "y": 0 }, { "id": "a", "x": 0, "y": 0 } ], "groups": [ { "id": "g", "slots": ["a", "z"] } ] },
              { "type": "body", "id": "slow", "name": "Slow", "step_ms": 0 }
            ]
            """);
        File.WriteAllText(Path.Combine(crawler, "bad.json"), """
            [
              {
                "type": "tactics",
                "id": "hall",
                "area": "crypt",
                "bodies": [
                  { "id": "a", "body": "tactics-rules:party", "party": true },
                  { "id": "b", "body": "tactics-rules:party", "party": true, "at": [0, 0] },
                  { "id": "rat", "body": "tactics-rules:rat", "at": [0, 0], "route": [[0, 0], [1, 1]] },
                  { "id": "skel", "body": "tactics-rules:skeleton" }
                ]
              }
            ]
            """);

        string report = Report(ModuleLoader.Load(crawler, [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]));
        Assert.Contains("slots[0].x: A slot's x is an offset", report, StringComparison.Ordinal);
        Assert.Contains("slots[1].id: Another slot already has this ID", report, StringComparison.Ordinal);
        Assert.Contains("The layout has no slot 'z'", report, StringComparison.Ordinal);
        Assert.Contains("body.timing $[1].step_ms", report, StringComparison.Ordinal);
        Assert.Contains("At most one body is the party", report, StringComparison.Ordinal);
        Assert.Contains("leave out at and route", report, StringComparison.Ordinal);
        Assert.Contains("[1, 1] isn't next to [0, 0]", report, StringComparison.Ordinal);
        Assert.Contains("Every body but the party's starts at a cell", report, StringComparison.Ordinal);
    }

    [Fact]
    public void TacticsAreCheckedAcrossTheModuleSet()
    {
        using TempModules modules = new();
        string crawler = CopyFixtures(modules);
        File.WriteAllText(Path.Combine(modules.Root, "tactics-rules", "ogre.json"), """
            [ { "type": "body", "id": "ogre", "name": "Ogre", "size": 3, "step_ms": 800 } ]
            """);
        File.WriteAllText(Path.Combine(crawler, "hall.json"), """
            [
              { "type": "area", "id": "hall", "name": "Hall", "clock": { "mode": "turn" }, "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } },
              { "type": "tactics", "id": "hall", "area": "hall", "bodies": [ { "id": "ogre", "body": "tactics-rules:ogre", "at": [1, 0] } ] },
              { "type": "tactics", "id": "hall_again", "area": "hall", "bodies": [ { "id": "r1", "body": "tactics-rules:rat", "at": [0, 0] }, { "id": "s1", "body": "tactics-rules:skeleton", "at": [0, 0] } ] }
            ]
            """);

        string report = Report(ModuleLoader.Load(crawler, [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]));
        Assert.Contains("already has tactics", report, StringComparison.Ordinal);
        Assert.Contains("runs in turns", report, StringComparison.Ordinal);
        Assert.Contains("'Ogre' takes 3 slots", report, StringComparison.Ordinal);
        Assert.Contains("'Skeleton' doesn't fit at [0, 0]", report, StringComparison.Ordinal);
    }

    [Fact]
    public void CellSlotsReplaceMaxActorsPerCell()
    {
        using TempModules modules = new();
        string crawler = CopyFixtures(modules);
        string crypt = Path.Combine(crawler, "crypt.json");
        File.WriteAllText(crypt, File.ReadAllText(crypt).Replace("\"name\": \"Crypt\",", "\"name\": \"Crypt\", \"max_actors_per_cell\": 2,", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(crawler, [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Contains(set.Diagnostics, d => d.Rule == "definition.unknown-field" && d.JsonPath!.EndsWith(".max_actors_per_cell", StringComparison.Ordinal));

        (_, CampaignRunner runner) = Start();
        Assert.Equal(4, runner.Actors.MaxPerCell());
    }

    /// <summary>Plays <paramref name="script"/> (default the crawler's) on <paramref name="campaign"/>, feeding each wait in <paramref name="chunks"/>; the facts and the final save.</summary>
    internal static string Run(Func<int, IEnumerable<int>> chunks, string? script = null, string? campaign = null, string? root = null)
    {
        (ModuleSet set, CampaignRunner runner) = Start(campaign, root);
        StringBuilder transcript = new();
        foreach (string line in File.ReadAllLines(script ?? CrawlerScript).Where(line => line.Length > 0 && !line.StartsWith('#')))
        {
            List<PlayFact> facts = [];
            if (line.StartsWith("wait ", StringComparison.Ordinal))
            {
                foreach (int chunk in chunks(CampaignRunner.ParseDuration(line[5..])!.Value))
                {
                    facts.AddRange(runner.Advance(chunk, DeterministicRandom.Shared));
                }
            }
            else
            {
                facts.AddRange(runner.Execute(line, DeterministicRandom.Shared));
            }

            transcript.AppendLine($"> {line}");
            foreach (PlayFact fact in facts)
            {
                transcript.AppendLine(fact.Describe());
            }
        }

        transcript.AppendLine(SaveFile.ToJson(runner.State, set));
        return transcript.ToString();
    }

    internal static (ModuleSet Set, CampaignRunner Runner) Start(string? campaign = null, string? root = null, Sdk.DomainRegistry? domains = null)
    {
        ModuleSet set = domains is null
            ? ModuleLoader.Load(campaign ?? Crawler, [root ?? Fixtures, Path.Combine(Rules.RepositoryRoot, "modules")])
            : ModuleLoader.Load(campaign ?? Crawler, [root ?? Fixtures, Path.Combine(Rules.RepositoryRoot, "modules")], domains: domains);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition tale = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, tale, CampaignRunner.StartingParty(rules, tale)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }

    internal static string Report(ModuleSet set) => string.Join("\n", set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}"));

    internal static List<string> Steps(JsonElement transcript) =>
        transcript.GetProperty("transcript").EnumerateArray()
            .Where(step => step.GetProperty("command").ValueKind == JsonValueKind.String)
            .Select(step => step.GetRawText())
            .ToList();

    private static JsonElement PlayIn(TempModules modules, params string[] args)
    {
        (int code, string output) = CampaignTests.Run(modules, ["play", "--json", .. args, "--modules", modules.Root, "--modules", Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(code == 0, output);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    internal static JsonElement Play(TempModules scratch, params string[] args)
    {
        (int code, string output) = CampaignTests.Run(scratch, ["play", "--json", .. args, "--modules", Fixtures]);
        Assert.True(code == 0, output);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    /// <summary>Copies the tactics fixtures into <paramref name="modules"/>; returns the crawler's copy.</summary>
    internal static string CopyFixtures(TempModules modules)
    {
        foreach (string module in Directory.GetDirectories(Fixtures))
        {
            CopyDirectory(module, Path.Combine(modules.Root, Path.GetFileName(module)));
        }

        return Path.Combine(modules.Root, "tactics-crawler");
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }
    }
}
