using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// The tactics domain's second slice (action timelines, cooldowns, interrupts,
/// follow-ups and phase facts) on the crawler and squad skirmish fixtures in
/// <c>Fixtures/tactics</c>.
/// </summary>
public sealed class TacticsActionTests
{
    private static string Fixtures => TacticsMovementTests.Fixtures;

    private static string Crawler => TacticsMovementTests.Crawler;

    private static string Skirmish => Path.Combine(Fixtures, "tactics-skirmish");

    private static string CrawlerActions => CampaignTests.Script("tactics-crawler-actions.script");

    private static string SkirmishScript => CampaignTests.Script("tactics-skirmish.script");

    [Fact]
    public void TheCrawlerAttacksWithWindupRecoveryCooldownsAndInterrupts()
    {
        using TempModules scratch = new();
        Golden.Verify("tactics-crawler-actions.txt", CliTranscript.Run(scratch.Root,
            ["play", "--campaign", Crawler, "--modules", Fixtures, "--seed", "1", "--script", CrawlerActions]));
    }

    [Fact]
    public void TheSquadFiresReloadsAndFixesBayonets()
    {
        using TempModules scratch = new();
        Golden.Verify("tactics-skirmish-play.txt", CliTranscript.Run(scratch.Root,
            ["module", "validate", Skirmish, "--modules", Fixtures],
            ["play", "--campaign", Skirmish, "--modules", Fixtures, "--seed", "1", "--script", SkirmishScript]));
    }

    [Theory]
    [InlineData("crawler", "wait 200ms", "windup")]
    [InlineData("crawler", "wait 400ms", "recovery")]
    [InlineData("skirmish", "act fix_bayonet 1", "windup")]
    [InlineData("skirmish", "wait 500ms", "recovery")]
    public void ASaveTakenMidActionResumesExactly(string fixture, string splitAfter, string phase)
    {
        (string campaign, string script) = fixture == "crawler" ? (Crawler, CrawlerActions) : (Skirmish, SkirmishScript);
        using TempModules scratch = new();
        string[] lines = File.ReadAllLines(script).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        int split = Array.IndexOf(lines, splitAfter) + 1;
        Assert.True(split > 0);
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);

        JsonElement whole = TacticsMovementTests.Play(scratch, "--campaign", campaign, "--seed", "1", "--script", script, "--save", "whole.json");
        TacticsMovementTests.Play(scratch, "--campaign", campaign, "--seed", "1", "--script", "first.script", "--save", "half.json");
        string half = File.ReadAllText(Path.Combine(scratch.Root, "half.json"));
        Assert.Contains($"\"phase\": \"{phase}\"", half, StringComparison.Ordinal);
        JsonElement resumed = TacticsMovementTests.Play(scratch, "--campaign", campaign, "--load", "half.json", "--script", "second.script", "--save", "resumed.json");

        List<string> resumedSteps = TacticsMovementTests.Steps(resumed);
        Assert.Equal(TacticsMovementTests.Steps(whole).TakeLast(resumedSteps.Count).ToList(), resumedSteps);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
    }

    [Theory]
    [InlineData("crawler")]
    [InlineData("skirmish")]
    public void ActionsRunTheSameHoweverTimeIsChunked(string fixture)
    {
        (string campaign, string script) = fixture == "crawler" ? (Crawler, CrawlerActions) : (Skirmish, SkirmishScript);
        string whole = TacticsMovementTests.Run(ms => [ms], script, campaign);
        Assert.Contains("is cut short in its windup", whole, StringComparison.Ordinal);
        Assert.Equal(whole, TacticsMovementTests.Run(ms => Enumerable.Repeat(1, ms), script, campaign));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 30), script, campaign));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 60), script, campaign));
    }

    [Fact]
    public void HooksRegisteredInCSharpDecideInterruptsAndFollowUps()
    {
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Skirmish, domains: TalesDomains.Build([new SteadyDrill()]));

        // Hale's shot is followed by nothing: the drill's hook declines the reload.
        List<PlayFact> facts = [.. runner.Execute("act fire 1", DeterministicRandom.Shared), .. runner.Advance(700, DeterministicRandom.Shared)];
        Assert.Contains(facts.OfType<ActionDoneFact>(), done => done.Action == "tactics-rules:fire");
        Assert.DoesNotContain(facts.OfType<ActionPhaseFact>(), phase => phase.FollowUp);

        // The drill also forbids cutting a reload short, so fixing a bayonet finds Hale busy, and readiness says so.
        runner.Execute("act reload 1", DeterministicRandom.Shared);
        Assert.StartsWith("busy until", ReadinessOf(runner, "1", "tactics-rules:fix_bayonet"), StringComparison.Ordinal);
        RefusedFact busy = Assert.Single(runner.Execute("act fix_bayonet 1", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("Hale is busy: Reload windup", busy.Describe(), StringComparison.Ordinal);

        // And it lets anything cut a bayonet's fixing short, which the data doesn't: readiness and acting agree.
        runner.Execute("act fix_bayonet 2", DeterministicRandom.Shared);
        Assert.Null(ReadinessOf(runner, "2", "tactics-rules:fire"));
        ActionInterruptedFact cut = Assert.Single(runner.Execute("act fire 2", DeterministicRandom.Shared).OfType<ActionInterruptedFact>());
        Assert.Equal(("tactics-rules:fix_bayonet", "tactics-rules:fire"), (cut.Action, cut.By));

        // Without the drill, the data rules decide: the reload follows and the bayonet cuts it short.
        (_, CampaignRunner plain) = TacticsMovementTests.Start(Skirmish);
        List<PlayFact> plainFacts = [.. plain.Execute("act fire 1", DeterministicRandom.Shared), .. plain.Advance(700, DeterministicRandom.Shared)];
        Assert.Contains(plainFacts.OfType<ActionPhaseFact>(), phase => phase.FollowUp && phase.Action == "tactics-rules:reload");
        Assert.Null(ReadinessOf(plain, "1", "tactics-rules:fix_bayonet"));
        Assert.Single(plain.Execute("act fix_bayonet 1", DeterministicRandom.Shared).OfType<ActionInterruptedFact>());
        plain.Execute("act fix_bayonet 2", DeterministicRandom.Shared);
        Assert.StartsWith("busy until", ReadinessOf(plain, "2", "tactics-rules:fire"), StringComparison.Ordinal);
        Assert.Single(plain.Execute("act fire 2", DeterministicRandom.Shared).OfType<RefusedFact>());
    }

    [Fact]
    public void ARunningActionKeepsTheItemCopyItStartedWith()
    {
        // Replaced: Hale starts fixing a bayonet on his musket, which is swapped for another musket in the windup.
        (ModuleSet set, CampaignRunner swapped) = TacticsMovementTests.Start(Skirmish);
        Definition musket = ItemNamed(set, "musket");
        Character hale = swapped.State.Party[0];
        swapped.Execute("act fix_bayonet 1", DeterministicRandom.Shared);
        hale.Equipment.RemoveAt(0);
        hale.Equipment.Add(ItemCopy.Default(musket));
        List<PlayFact> facts = swapped.Advance(1000, DeterministicRandom.Shared);
        ActionInterruptedFact lost = Assert.Single(facts.OfType<ActionInterruptedFact>());
        Assert.Equal(("tactics-rules:fix_bayonet", "item"), (lost.Action, lost.Cause));
        Assert.False(hale.Equipment.CopyAt(0).State["bayonet_fixed"].Boolean);

        // Moved: a sword is put before the musket in the windup, and the game is saved and loaded there.
        (_, CampaignRunner moved) = TacticsMovementTests.Start(Skirmish);
        moved.Execute("act fix_bayonet 1", DeterministicRandom.Shared);
        moved.State.Party[0].Equipment.Insert(0, ItemCopy.Default(ItemNamed(set, "sword")));
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(SaveFile.ToJson(moved.State, set)), "mid-windup", set, problems);
        Assert.True(loaded is not null, string.Join("\n", problems));
        CampaignRunner resumed = new(set.Rules!, loaded);

        // Both fix the bayonet on the musket it started with, now in the second slot, the same way.
        List<PlayFact> straight = moved.Advance(1000, DeterministicRandom.Shared);
        Assert.Equal(straight.Select(fact => fact.Describe()), resumed.Advance(1000, DeterministicRandom.Shared).Select(fact => fact.Describe()));
        Assert.Contains(straight.OfType<ActionDoneFact>(), done => done.Action == "tactics-rules:fix_bayonet");
        Assert.DoesNotContain(straight, fact => fact is ActionInterruptedFact);
        foreach (CampaignRunner runner in new[] { moved, resumed })
        {
            Assert.True(runner.State.Party[0].Equipment.CopyAt(1).State["bayonet_fixed"].Boolean);
        }
    }

    [Fact]
    public void AnActionWhoseItemLeftTheEquipmentEndsTheSameWithOrWithoutASaveInBetween()
    {
        // Hale unequips the musket he is fixing a bayonet on, the game is saved, and he equips it again.
        (ModuleSet set, CampaignRunner straight) = TacticsMovementTests.Start(Skirmish);
        straight.Execute("act fix_bayonet 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(straight.Execute("unequip 1 tactics-rules:musket", DeterministicRandom.Shared), fact => fact is RefusedFact);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(SaveFile.ToJson(straight.State, set)), "unequipped", set, problems);
        Assert.True(loaded is not null, string.Join("\n", problems));
        CampaignRunner resumed = new(set.Rules!, loaded);

        // Leaving the equipment ended the action's hold on the copy in both: the commit finds it gone.
        List<string>[] runs = new List<string>[2];
        foreach ((CampaignRunner runner, int index) in new[] { (straight, 0), (resumed, 1) })
        {
            Assert.DoesNotContain(runner.Execute("equip 1 tactics-rules:musket", DeterministicRandom.Shared), fact => fact is RefusedFact);
            List<PlayFact> facts = runner.Advance(1000, DeterministicRandom.Shared);
            ActionInterruptedFact lost = Assert.Single(facts.OfType<ActionInterruptedFact>());
            Assert.Equal(("tactics-rules:fix_bayonet", "item"), (lost.Action, lost.Cause));
            Assert.False(runner.State.Party[0].Equipment.CopyAt(0).State["bayonet_fixed"].Boolean);
            runs[index] = facts.Select(fact => fact.Describe()).ToList();
        }

        Assert.Equal(runs[0], runs[1]);
    }

    private static Definition ItemNamed(ModuleSet set, string id) =>
        set.Rules!.OfType(DefinitionTypes.Item).Single(item => item.QualifiedId == $"tactics-rules:{id}");

    private static string? ReadinessOf(CampaignRunner runner, string actor, string action)
    {
        ReadinessFact ready = Assert.Single(runner.Execute($"ready {actor}", DeterministicRandom.Shared).OfType<ReadinessFact>());
        return Assert.Single(Assert.Single(ready.Actors).Options, option => option.Action == action).Why;
    }

    [Fact]
    public void TheRegistryRefusesAHookForAPointNoDomainDeclares()
    {
        HookPoint<string, string> nowhere = new("nowhere", "Nothing declares this.", [], query => [], ExprType.Text, answer => answer!.Value.Text);
        InvalidOperationException problem = Assert.Throws<InvalidOperationException>(() => DomainRegistry.Build([new Stray(nowhere)]));
        Assert.Contains("which no registered domain declares", problem.Message, StringComparison.Ordinal);
        Assert.Contains("hook points", Schema("domains"), StringComparison.Ordinal);
    }

    [Fact]
    public void ABodyThatIsntThePartyActsWithoutItemsOrOperations()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string bodies = Path.Combine(modules.Root, "tactics-rules", "bodies.json");
        File.WriteAllText(bodies, File.ReadAllText(bodies).Replace("\"actions\": [\"howl\"]", "\"actions\": [\"howl\", \"fire\"]", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-skirmish"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        string report = TacticsMovementTests.Report(set);
        Assert.Contains("tactics.actions", report, StringComparison.Ordinal);
        Assert.Contains("'Raider' isn't the party", report, StringComparison.Ordinal);
        Assert.Contains("uses a musket", report, StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaDescribesTimedActionsAndTheInterruptEvent()
    {
        string timed = Schema("timed_action");
        Assert.Contains("windup", timed, StringComparison.Ordinal);
        Assert.Contains("follow_ups", timed, StringComparison.Ordinal);
        Assert.Contains("interrupt:", Schema("events"), StringComparison.Ordinal);
        Assert.Contains("act <action> [actor|all]", Schema("domains"), StringComparison.Ordinal);
    }

    private static string Schema(string topic)
    {
        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", topic], output, Rules.RepositoryRoot));
        return output.ToString();
    }

    /// <summary>A native-style domain that answers the tactics hooks in C#: a reload is never cut short, fixing a bayonet always can be, and nothing follows a shot.</summary>
    private sealed class SteadyDrill : ITalesDomain
    {
        public string Id => "steady-drill";

        public string Description => "Test drill: reloads finish, and shots aren't followed up.";

        public void Register(DomainRegistration domain)
        {
            domain.Hook(TacticsHooks.Interrupt, "steady.reload", "A reload is never cut short by another action; fixing a bayonet always can be.", (_, query) =>
                (query.Action, query.Cause) switch
                {
                    ("tactics-rules:reload", "action") => new InterruptAnswer(false),
                    ("tactics-rules:fix_bayonet", "action") => new InterruptAnswer(true),
                    _ => null,
                });
            domain.Hook(TacticsHooks.FollowUp, "steady.no-follow-up", "Nothing follows a shot.", (_, query) =>
                query.Action == "tactics-rules:fire" ? new FollowUpAnswer(null) : null);
        }
    }

    private sealed class Stray(HookPoint<string, string> point) : ITalesDomain
    {
        public string Id => "stray";

        public string Description => "Test: a hook for an undeclared point.";

        public void Register(DomainRegistration domain) => domain.Hook(point, "stray.hook", "Answers nothing.", (_, _) => null);
    }
}
