using System.Text.Json;
using RustyTales.Cli;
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
/// The tactics domain's behavior machines: the skirmish's walled orchard, where a warden
/// patrols, notices, chases and searches, and the crawler's ossuary, where a sniper holds
/// its range and a rat flees (<c>Fixtures/tactics</c>, in orchard.json, ossuary.json and
/// tactics-rules/behaviors.json).
/// </summary>
public sealed class TacticsBehaviorTests
{
    private static string Fixtures => TacticsMovementTests.Fixtures;

    private static string Crawler => TacticsMovementTests.Crawler;

    private static string Skirmish => Path.Combine(Fixtures, "tactics-skirmish");

    private static string OrchardScript => CampaignTests.Script("tactics-orchard.script");

    private static string OssuaryScript => CampaignTests.Script("tactics-ossuary.script");

    [Fact]
    public void TheOrchardWardenPatrolsNoticesChasesAndSearches()
    {
        using TempModules scratch = new();
        string transcript = CliTranscript.Run(scratch.Root, ["play", "--campaign", Skirmish, "--modules", Fixtures, "--seed", "1", "--script", OrchardScript]);
        foreach (string change in new[] { "from patrol to alert", "from alert to chase", "from chase to search", "from search to chase" })
        {
            Assert.Contains(change, transcript, StringComparison.Ordinal);
        }

        Golden.Verify("tactics-orchard-play.txt", transcript);
    }

    [Fact]
    public void TheOssuarySniperHoldsItsRangeAndTheRatFlees()
    {
        using TempModules scratch = new();
        string transcript = CliTranscript.Run(scratch.Root,
            ["module", "validate", Path.Combine(Fixtures, "tactics-rules"), "--modules", Fixtures],
            ["play", "--campaign", Crawler, "--modules", Fixtures, "--seed", "1", "--script", OssuaryScript]);
        Assert.Contains("Carrion rat goes from watch to flee", transcript, StringComparison.Ordinal);
        Assert.Contains("Bone sniper steps from [3, 1] to [4, 1]", transcript, StringComparison.Ordinal);
        Golden.Verify("tactics-ossuary-play.txt", transcript);
    }

    /// <summary>With nobody in sight, whoever holds stays, however near or far the cell is where they last saw a foe, and faces it (#12644).</summary>
    [Theory]
    [InlineData(4, 1, 0, Facing.West)]
    [InlineData(5, 2, 0, Facing.South)]
    [InlineData(1, 1, 0, Facing.West)]
    [InlineData(5, 2, 9, Facing.West)]
    public void WhoeverHoldsStaysWhenItsFoeIsOutOfSight(int seenX, int seenY, int hearing, Facing faces)
    {
        TacticalBody sniper = HoldingSniper(hearing, (seenX, seenY));
        Assert.Equal("keep_off", sniper.Mind!.State);
        Assert.Equal((5, 1, faces), (sniper.X, sniper.Y, sniper.Facing));
    }

    /// <summary>Whoever was attacked from farther off than they see comes into range, or one could be shot at for ever without doing anything. It goes for whoever did it, as long as they stand, and not for those with them.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void WhoeverWasAttackedKeepsTheirRangeOutOfSightToWhoDidIt(bool byTheParty, bool andFell)
    {
        TacticalBody sniper = HoldingSniper(hearing: 0, (0, 1), runner =>
        {
            Assert.Equal(2, runner.State.Party.Count);
            Character ada = runner.State.Party[0];
            ada.Tracks["hp"].Current = andFell ? 0 : ada.Tracks["hp"].Current;
            return byTheParty ? ada.Id : "someone.else";
        });
        Assert.Equal("party", sniper.Mind!.Target);
        Assert.True((byTheParty && !andFell) == sniper.X < 5, $"It is at [{sniper.X}, {sniper.Y}].");
    }

    /// <summary>The ossuary's sniper after a second and a half of holding, which sees one cell far and last saw the party at <paramref name="seen"/>. The party is at [0, 1].</summary>
    private static TacticalBody HoldingSniper(int hearing, (int X, int Y) seen, Func<CampaignRunner, string>? attacker = null)
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string behaviors = Path.Combine(modules.Root, "tactics-rules", "behaviors.json");
        Rewrite(behaviors, "\"sight\": 6,", $"\"sight\": 1, \"hearing\": {hearing},");
        Rewrite(behaviors, "\"start\": \"wait\"", "\"start\": \"keep_off\"");
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Path.Combine(modules.Root, "tactics-crawler"), modules.Root);
        runner.Execute("interact", DeterministicRandom.Shared);
        runner.Execute("interact", DeterministicRandom.Shared);
        TacticalBody sniper = TacticsDomain.StateOf(runner.State.Domains).Areas[runner.State.Area.QualifiedId]["sniper"];
        long now = runner.State.Clock.ElapsedMs;
        sniper.Mind = new BehaviorMind { State = "keep_off", SinceMs = now, NextMs = now, Target = "party", Seen = seen, SeenMs = now };
        (sniper.Provoked, sniper.ProvokedBy) = (attacker is not null, attacker?.Invoke(runner));

        runner.Execute("wait 1500ms", DeterministicRandom.Shared);
        return sniper;
    }

    [Fact]
    public void ASaveTakenWhileAWardenSearchesResumesExactly()
    {
        using TempModules scratch = new();
        string[] lines = File.ReadAllLines(OrchardScript).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        int split = Array.IndexOf(lines, "wait 1100ms") + 1;
        Assert.True(split > 0);
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);

        JsonElement whole = TacticsMovementTests.Play(scratch, "--campaign", Skirmish, "--seed", "1", "--script", OrchardScript, "--save", "whole.json");
        TacticsMovementTests.Play(scratch, "--campaign", Skirmish, "--seed", "1", "--script", "first.script", "--save", "half.json");
        Assert.Contains("\"state\": \"search\"", File.ReadAllText(Path.Combine(scratch.Root, "half.json")), StringComparison.Ordinal);
        JsonElement resumed = TacticsMovementTests.Play(scratch, "--campaign", Skirmish, "--load", "half.json", "--script", "second.script", "--save", "resumed.json");

        List<string> resumedSteps = TacticsMovementTests.Steps(resumed);
        Assert.Equal(TacticsMovementTests.Steps(whole).TakeLast(resumedSteps.Count).ToList(), resumedSteps);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
    }

    [Theory]
    [InlineData("orchard")]
    [InlineData("ossuary")]
    public void BehaviorsRunTheSameHoweverTimeIsChunked(string fixture)
    {
        (string campaign, string script) = fixture == "orchard" ? (Skirmish, OrchardScript) : (Crawler, OssuaryScript);
        string whole = TacticsMovementTests.Run(ms => [ms], script, campaign);
        Assert.Contains("goes from", whole, StringComparison.Ordinal);
        Assert.Equal(whole, TacticsMovementTests.Run(ms => Enumerable.Repeat(1, ms), script, campaign));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 30), script, campaign));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 60), script, campaign));
    }

    [Fact]
    public void ASearchWithNowhereToLookWandersTheSameHoweverTimeIsChunked()
    {
        // A warden that starts out searching, with no foe seen, wanders: each step it picks
        // from its keyed stream for that millisecond.
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string behaviors = Path.Combine(modules.Root, "tactics-rules", "behaviors.json");
        File.WriteAllText(behaviors, File.ReadAllText(behaviors).Replace("\"start\": \"patrol\"", "\"start\": \"search\"", StringComparison.Ordinal).Replace("\"give_up_ms\": 2400", "\"give_up_ms\": 99999", StringComparison.Ordinal));
        string script = Path.Combine(modules.Root, "wander.script");
        File.WriteAllLines(script, ["interact", "interact", "wait 4s", "bodies"]);
        string campaign = Path.Combine(modules.Root, "tactics-skirmish");

        string whole = TacticsMovementTests.Run(ms => [ms], script, campaign, modules.Root);
        List<string> steps = whole.Split('\n').Where(line => line.Contains("Orchard warden steps from", StringComparison.Ordinal)).ToList();
        Assert.True(steps.Count >= 5, whole);
        Assert.True(steps.Select(line => line[line.IndexOf("to [", StringComparison.Ordinal)..]).Distinct().Count() >= 3, whole);
        Assert.Equal(whole, TacticsMovementTests.Run(ms => Enumerable.Repeat(1, ms), script, campaign, modules.Root));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 60), script, campaign, modules.Root));
    }

    [Fact]
    public void AHookRegisteredInCSharpHoldsBackATransition()
    {
        // A drill that never lets a body give chase: the warden notices the squad, but stays alert.
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Skirmish, domains: TalesDomains.Build([new NoChase()]));
        List<PlayFact> facts = [];
        foreach (string line in new[] { "interact", "interact", "forward" })
        {
            facts.AddRange(runner.Execute(line, DeterministicRandom.Shared));
        }

        facts.AddRange(runner.Advance(600, DeterministicRandom.Shared));
        facts.AddRange(runner.Execute("forward", DeterministicRandom.Shared));
        facts.AddRange(runner.Advance(3000, DeterministicRandom.Shared));
        List<BehaviorStateFact> changes = facts.OfType<BehaviorStateFact>().ToList();
        Assert.Contains(changes, change => change.To == "alert");
        Assert.DoesNotContain(changes, change => change.To == "chase");
    }

    [Theory]
    [InlineData("\"start\": \"wait\"", "\"start\": \"lurk\"", "start names a state")]
    [InlineData("{ \"state\": \"keep_off\", \"when\"", "{ \"state\": \"keep_away\", \"when\"", "'keep_away' isn't one of this behavior's states")]
    [InlineData("\"wait\": { \"do\": \"alert\",", "\"wait\": { \"do\": \"alert\", \"min\": 1,", "min is for a state that does hold_range, not alert")]
    [InlineData("\"min\": 2, \"max\": 3", "\"min\": 3, \"max\": 2", "max is at least min")]
    [InlineData("\"min\": 2, \"max\": 3", "\"max\": 1", "max is at least min (2, the default)")]
    [InlineData("\"parameters\": { \"give_up_ms\": 2400 }", "\"parameters\": { \"distance\": 2400 }", "behavior.distance is what the body knows as it thinks")]
    [InlineData("\"when\": \"behavior.since_seen_ms > 2000\"", "\"when\": \"behavior.patience > 2000\"", "'patience' is not a parameter of this behavior")]
    public void BehaviorsAreCheckedWhenTheyRead(string find, string replace, string expected)
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string behaviors = Path.Combine(modules.Root, "tactics-rules", "behaviors.json");
        string text = File.ReadAllText(behaviors);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(behaviors, text.Replace(find, replace, StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Contains(expected, TacticsMovementTests.Report(set), StringComparison.Ordinal);
    }

    [Fact]
    public void AMaxNoLessThanTheDefaultMinReadsClean()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string behaviors = Path.Combine(modules.Root, "tactics-rules", "behaviors.json");
        File.WriteAllText(behaviors, File.ReadAllText(behaviors).Replace("\"min\": 2, \"max\": 3", "\"max\": 2", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.DoesNotContain("max is at least min", TacticsMovementTests.Report(set), StringComparison.Ordinal);
    }

    [Fact]
    public void AChaserGoesAroundABodyInItsWay()
    {
        // A thicket that hides nothing stands in the warden's straight way to the squad: it
        // goes round by the north rather than trying the thicket's cell forever.
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        Rewrite(Path.Combine(modules.Root, "tactics-rules", "behaviors.json"), "\"blocks\": [\"sight\"]", "\"blocks\": []");
        Rewrite(Path.Combine(modules.Root, "tactics-skirmish", "orchard.json"), "\"at\": [2, 1], \"facing\": \"east\"", "\"at\": [5, 2], \"facing\": \"east\"");
        Rewrite(Path.Combine(modules.Root, "tactics-skirmish", "orchard.json"), "\"at\": [6, 0], \"facing\": \"west\", \"route\": [[6, 0], [5, 0], [5, 1], [6, 1]],", "\"at\": [6, 2], \"facing\": \"west\",");
        string script = Path.Combine(modules.Root, "detour.script");
        File.WriteAllLines(script, ["interact", "interact", "forward", "wait 4s", "bodies"]);

        string transcript = TacticsMovementTests.Run(ms => [ms], script, Path.Combine(modules.Root, "tactics-skirmish"), modules.Root);
        Assert.Contains("Orchard warden goes from alert to chase", transcript, StringComparison.Ordinal);
        Assert.Contains("Orchard warden steps from [6, 2] to [6, 1]", transcript, StringComparison.Ordinal);
        Assert.Contains("Orchard warden steps from [5, 1] to [4, 1]", transcript, StringComparison.Ordinal);
    }

    [Fact]
    public void AFleeingBodyTakesAnotherWayWhenItsBestIsTaken()
    {
        // The rat's best way off (east, still in line) is a thicket's cell: it backs off north instead.
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string ossuary = Path.Combine(modules.Root, "tactics-crawler", "ossuary.json");
        Rewrite(ossuary, "\"at\": [2, 0], \"facing\": \"south\"", "\"at\": [3, 1], \"facing\": \"west\"");
        Rewrite(ossuary, "{ \"id\": \"sniper\", \"body\": \"tactics-rules:archer\", \"name\": \"Bone sniper\", \"at\": [5, 1], \"facing\": \"west\", \"behavior\": \"tactics-rules:sniper\" }", "{ \"id\": \"thicket\", \"body\": \"tactics-rules:thicket\", \"at\": [4, 1], \"facing\": \"west\" }");
        string script = Path.Combine(modules.Root, "flee.script");
        File.WriteAllLines(script, ["interact", "interact", "forward", "wait 2s", "bodies"]);

        string transcript = TacticsMovementTests.Run(ms => [ms], script, Path.Combine(modules.Root, "tactics-crawler"), modules.Root);
        Assert.Contains("Carrion rat goes from watch to flee", transcript, StringComparison.Ordinal);
        Assert.Contains("Carrion rat steps from [3, 1] to [3, 0]", transcript, StringComparison.Ordinal);
        Assert.DoesNotContain("Carrion rat steps from [3, 1] to [4, 1]", transcript, StringComparison.Ordinal);
    }

    private static void Rewrite(string path, string find, string replace)
    {
        string text = File.ReadAllText(path);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(path, text.Replace(find, replace, StringComparison.Ordinal));
    }

    [Fact]
    public void ThePartyBodyCantTakeABehavior()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string ossuary = Path.Combine(modules.Root, "tactics-crawler", "ossuary.json");
        File.WriteAllText(ossuary, File.ReadAllText(ossuary).Replace("\"party\": true }", "\"party\": true, \"behavior\": \"tactics-rules:skittish\" }", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Contains("only other bodies take a behavior", TacticsMovementTests.Report(set), StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaDescribesBehaviorsAndTheirHooks()
    {
        string behavior = Schema("tactical_behavior");
        foreach (string field in new[] { "states (required)", "do (required)", "to (optional)", "think_ms (optional)" })
        {
            Assert.Contains(field, behavior, StringComparison.Ordinal);
        }

        Assert.Contains("behavior (optional)", Schema("tactics"), StringComparison.Ordinal);
        string scripts = Schema("scripts");
        Assert.Contains("tactics.behavior_guard(", scripts, StringComparison.Ordinal);
        Assert.Contains("tactics.behavior_score(", scripts, StringComparison.Ordinal);
        Assert.Contains("TacticalFoe {", scripts, StringComparison.Ordinal);
        Assert.Contains("noise (optional)", Schema("timed_action"), StringComparison.Ordinal);
        Assert.Contains("behavior.heard", behavior, StringComparison.Ordinal);
        Assert.Contains("behavior.since_heard_ms", behavior, StringComparison.Ordinal);
    }

    [Fact]
    public void ALoudTimedActionAlertsAPatrollingEnemyBeyondSightAndPassiveHearing()
    {
        using TempModules scratch = new();
        scratch.Module("noise-rules", "ruleset");
        scratch.Write("noise-rules/defs.json", """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
          { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
          { "type": "class", "id": "rifleman", "name": "Rifleman", "levels": [{ "xp": 0, "hp": "10" }] },
          { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" },
          { "type": "combat", "id": "skirmish", "name": "Skirmish", "round_seconds": 6, "track": "hp", "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "1d6", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never" },
          { "type": "character", "id": "guard", "name": "Guard", "vitals": { "tracks": { "hp": "10" } }, "combat": { "xp": 10 } },
          {
            "type": "timed_action",
            "id": "whisper",
            "name": "Whisper",
            "windup_ms": "100",
            "effect_ms": "50",
            "recovery_ms": "50"
          },
          {
            "type": "timed_action",
            "id": "volley",
            "name": "Volley",
            "windup_ms": "100",
            "effect_ms": "50",
            "recovery_ms": "50",
            "noise": 9
          },
          {
            "type": "body",
            "id": "squad",
            "name": "Squad",
            "faction": "party",
            "step_ms": 300,
            "turn_ms": 100,
            "actions": ["whisper", "volley"]
          },
          {
            "type": "body",
            "id": "sentry",
            "name": "Sentry",
            "faction": "foe",
            "step_ms": 300,
            "turn_ms": 100,
            "actions": []
          },
          {
            "type": "tactical_behavior",
            "id": "corridor_patrol",
            "name": "Corridor Patrol",
            "think_ms": 200,
            "sight": 3,
            "hearing": 2,
            "view": "front",
            "start": "patrol",
            "states": {
              "patrol": {
                "do": "patrol",
                "to": [
                  { "state": "alert", "when": "behavior.foes_seen > 0 or behavior.heard > 0" }
                ]
              },
              "alert": {
                "do": "alert",
                "to": [
                  { "state": "search", "when": "behavior.state_ms >= 200" }
                ]
              },
              "search": {
                "do": "search",
                "to": [
                  { "state": "patrol", "when": "behavior.state_ms >= 5000" }
                ]
              }
            }
          }
        ]
        """);

        scratch.Module("noise-art", "assets");
        string campDir = scratch.Manifest("noise-camp", $$"""
        {
          "format": 1,
          "id": "noise-camp",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Noise Campaign",
          "requires": [{{TempModules.Require("noise-rules", "*")}}, {{TempModules.Require("noise-art", "*")}}],
          "provenance": "Test fixture."
        }
        """);
        scratch.Write("noise-camp/defs.json", """
        [
          {
            "type": "character",
            "id": "ada",
            "name": "Ada",
            "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
            "stats": { "str": 12 },
            "progression": { "creation": "noise-rules:c", "levels": [{ "class": "noise-rules:rifleman", "gain": 10 }], "experience": 0 }
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Garrison Hall",
            "clock": { "mode": "real_time" },
            "map": [
              "+--+--+--+--+--+--+--+--+--+--+",
              "|                             |",
              "+--+--+--+--+--+--+--+--+--+--+"
            ],
            "entries": { "in": { "at": [0, 0], "facing": "east" } }
          },
          {
            "type": "tactics",
            "id": "hall",
            "area": "hall",
            "bodies": [
              { "id": "party", "body": "noise-rules:squad", "party": true },
              { "id": "patrol", "body": "noise-rules:sentry", "name": "Hall Sentry", "at": [7, 0], "facing": "east", "route": [[7, 0], [8, 0]], "behavior": "noise-rules:corridor_patrol", "members": [{ "id": "g1", "character": "noise-rules:guard", "name": "Guard" }] }
            ]
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Noise Test",
            "start": { "area": "hall", "entry": "in" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["ada"]
          }
        ]
        """);

        using StringWriter validateOut = new();
        Assert.True(TalesCli.Run(["module", "validate", campDir, "--modules", scratch.Root], validateOut, scratch.Root) == TalesCli.Ok, validateOut.ToString());

        string quietScript = Path.Combine(scratch.Root, "quiet.script");
        File.WriteAllLines(quietScript, ["wait 600ms", "act whisper Ada", "wait 600ms", "behaviors"]);
        string quietOut = CliTranscript.Run(scratch.Root, ["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "1", "--script", quietScript]);
        Assert.DoesNotContain("goes from patrol to alert", quietOut, StringComparison.Ordinal);
        Assert.Contains("Hall Sentry (patrol): patrol", quietOut, StringComparison.Ordinal);

        string loudScript = Path.Combine(scratch.Root, "loud.script");
        File.WriteAllLines(loudScript, ["wait 600ms", "act volley Ada", "wait 1600ms", "behaviors", "bodies"]);
        string loudOut = CliTranscript.Run(scratch.Root, ["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "1", "--script", loudScript]);
        Assert.Contains("Hall Sentry goes from patrol to alert", loudOut, StringComparison.Ordinal);
        Assert.Contains("Hall Sentry goes from alert to search", loudOut, StringComparison.Ordinal);
        Assert.Contains("last heard a noise at", loudOut, StringComparison.Ordinal);
        // Sentry moves west toward the party's shot at [0, 0]; its initial [7, 0]->[6, 0] step is beyond
        // the default 5-cell sight radius (#13051), while stepping into [5, 0] enters party sight.
        Assert.DoesNotContain("Hall Sentry steps from [7, 0] to [6, 0]", loudOut, StringComparison.Ordinal);
        Assert.Contains("Hall Sentry steps from [6, 0] to [5, 0]", loudOut, StringComparison.Ordinal);

        // Saving between the loud effect (t=700ms) and the sentry's next think (t=800ms) preserves heard state.
        string split1 = Path.Combine(scratch.Root, "split1.script");
        string split2 = Path.Combine(scratch.Root, "split2.script");
        File.WriteAllLines(split1, ["wait 600ms", "act volley Ada", "wait 100ms"]);
        File.WriteAllLines(split2, ["wait 1500ms", "behaviors"]);
        CliTranscript.Run(scratch.Root, ["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "1", "--script", split1, "--save", "mid-noise.json"]);
        Assert.Contains("\"heard\": true", File.ReadAllText(Path.Combine(scratch.Root, "mid-noise.json")), StringComparison.Ordinal);
        string resumedOut = CliTranscript.Run(scratch.Root, ["play", "--campaign", campDir, "--modules", scratch.Root, "--load", "mid-noise.json", "--script", split2]);
        Assert.Contains("Hall Sentry goes from patrol to alert", resumedOut, StringComparison.Ordinal);
        Assert.Contains("Hall Sentry goes from alert to search", resumedOut, StringComparison.Ordinal);
    }

    private static string Schema(string topic)
    {
        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", topic], output, Rules.RepositoryRoot));
        return output.ToString();
    }

    /// <summary>A native-style domain that answers the behavior guard in C#: no body ever moves to a chase state.</summary>
    private sealed class NoChase : ITalesDomain
    {
        public string Id => "no-chase";

        public string Description => "Test drill: never give chase.";

        public void Register(DomainRegistration domain) =>
            domain.Hook(TacticsHooks.BehaviorGuard, "no-chase.guard", "Never move to a chase.", (_, query) =>
                query.At.To == "chase" ? new BehaviorGuardAnswer(false) : null);
    }
}
