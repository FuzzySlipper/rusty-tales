using System.Text.Json.Nodes;
using RustyTales.Core;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused checks for Den 11601 tactics &amp; defeat enablers:
/// <c>tactics.may_move</c> movement lock, <c>ally</c> and <c>area</c> timed-action targets,
/// behavior <c>hearing</c> radius across walls, and <c>party.defeat</c> respawn hook.
/// </summary>
public sealed class TacticsConsumerGapsTests
{
    private sealed class ReformLockDomain : ITalesDomain
    {
        public string Id => "reform-lock";
        public string Description => "Test domain locking movement while re-forming.";
        public void Register(DomainRegistration domain) =>
            domain.Hook(TacticsHooks.MayMove, "reform-lock.may_move", "Lock movement while re-forming.", (_, query) =>
                query.Party && query.Reforming ? new MayMoveAnswer("formation change in progress") : new MayMoveAnswer(null));
    }

    private sealed class RespawnDomain : ITalesDomain
    {
        public List<PartyDefeatedRaised> Raised { get; } = [];
        public string Id => "respawn-test";
        public string Description => "Test domain respawning the party on defeat.";
        public void Register(DomainRegistration domain)
        {
            domain.Hook(RpgHooks.PartyDefeat, "respawn-test.defeat", "Respawn at sewer start.", (_, _) => new PartyDefeatAnswer("phased-camp:sewer/start"));
            domain.On(RpgHooks.PartyDefeated, "respawn-test.defeated", "Record outcome.", (_, raised) => Raised.Add(raised));
        }
    }

    [Fact]
    public void MayMoveHookLocksMovementWhileReformingAndReleasesWhenDone()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        DomainRegistry domains = TalesDomains.Build([new ReformLockDomain()]);
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")], domains: domains);
        Assert.True(set.IsValid, TacticsMovementTests.Report(set));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 7UL);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Start a timed re-form (takes 600ms windup).
        Assert.DoesNotContain(runner.Execute("formation place Ada 1,0", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.DoesNotContain(runner.Execute("formation execute", DeterministicRandom.Shared), f => f is RefusedFact);

        // Movement and turning are locked while re-forming.
        RefusedFact stepLocked = Assert.Single(runner.Execute("forward", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("formation change in progress", stepLocked.Reason, StringComparison.Ordinal);
        RefusedFact turnLocked = Assert.Single(runner.Execute("left", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("formation change in progress", turnLocked.Reason, StringComparison.Ordinal);

        // Once the re-form finishes, movement unlocks.
        runner.Execute("wait 1s", DeterministicRandom.Shared);
        Assert.DoesNotContain(runner.Execute("left", DeterministicRandom.Shared), f => f is RefusedFact);
    }

    [Fact]
    public void AllyTargetHealsChosenOrMostInjuredMemberAndAreaTargetStrikesEveryStandingMember()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);

        // Add an ally-targeted repair action and an area blast action to tactics-rules.
        modules.Write("tactics-rules/extra_targets.json", """
            [
              {
                "type": "timed_action",
                "id": "mend_ally",
                "name": "Mend",
                "windup_ms": "100",
                "recovery_ms": "100",
                "target": { "shape": "ally" },
                "hit": [ { "op": "heal", "track": "hp", "amount": "5" } ]
              },
              {
                "type": "timed_action",
                "id": "arc_blast",
                "name": "Arc blast",
                "windup_ms": "100",
                "recovery_ms": "100",
                "target": { "shape": "area", "range": 2, "lanes": 1 },
                "hit": [ { "op": "damage", "track": "hp", "amount": "3" } ]
              }
            ]
            """);
        string membersPath = Path.Combine(modules.Root, "tactics-rules", "members.json");
        string membersJson = File.ReadAllText(membersPath);
        File.WriteAllText(membersPath, membersJson.Replace(
            "\"actions\": [\"javelin\", \"spear\"]",
            "\"actions\": [\"javelin\", \"spear\", \"mend_ally\", \"arc_blast\"]",
            StringComparison.Ordinal));

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, TacticsMovementTests.Report(set));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 11UL);
        // Start in the catacomb facing east toward the 3-rat pack at [2, 1] (party at [1, 1] facing east).
        Definition catacomb = rules.Find(DefinitionTypes.Area, "tactics-crawler:catacomb", out _)!;
        state.Area = catacomb;
        state.X = 1;
        state.Y = 1;
        state.Facing = Facing.East;
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Injure Ada so Brom's default ally target automatically chooses Ada.
        Character ada = runner.State.Party[0];
        ada.Tracks["hp"].Current = 10;
        List<PlayFact> aimFacts = runner.Execute("act mend_ally Brom", DeterministicRandom.Shared);
        ActionAimedFact aimed = Assert.Single(aimFacts.OfType<ActionAimedFact>());
        Assert.Equal(ada.Id, aimed.Target);
        Assert.Equal("Ada", aimed.TargetName);
        runner.Execute("wait 200ms", DeterministicRandom.Shared);
        Assert.Equal(15, ada.Tracks["hp"].Current);

        // Explicit ally target by name works too.
        Assert.DoesNotContain(runner.Execute("act mend_ally Brom at Ada", DeterministicRandom.Shared), f => f is RefusedFact);
        runner.Execute("wait 200ms", DeterministicRandom.Shared);
        Assert.Equal(20, ada.Tracks["hp"].Current);

        // Move to face the 3-rat pack (at [2, 1] or wherever placed in catacomb) and fire an area blast.
        MembersFact before = Assert.Single(runner.Execute("members", DeterministicRandom.Shared).OfType<MembersFact>());
        BodiesFact bodies = Assert.Single(runner.Execute("bodies", DeterministicRandom.Shared).OfType<BodiesFact>());
        BodiesFact.Entry pack = bodies.Bodies.First(b => b.Id == "rats");
        state.X = pack.At.X - 1;
        state.Y = pack.At.Y;
        state.Facing = Facing.East;
        runner.SyncTactics(DeterministicRandom.Shared);
        // Ensure party body is at (pack.At.X - 1, pack.At.Y) facing east.
        List<PlayFact> blastStart = runner.Execute("act arc_blast Ada", DeterministicRandom.Shared);
        Assert.DoesNotContain(blastStart, f => f is RefusedFact);
        List<PlayFact> blastHits = runner.Execute("wait 200ms", DeterministicRandom.Shared);
        List<BodyHitFact> ratHits = blastHits.OfType<BodyHitFact>().Where(h => h.Struck == "rats").ToList();
        // Every standing rat in the 3-rat pack was struck in one blast!
        Assert.Equal(3, ratHits.Count);
        Assert.Equal(3, ratHits.Select(h => h.Member).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void HearingRadiusDetectsFoesThroughWallsAndBehindFacing()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        // A walled room splitting party at [0, 0] and a sentry at [2, 0] facing east (away, behind a wall).
        modules.Write("tactics-crawler/hearing_test.json", """
            [
              {
                "type": "tactical_behavior",
                "id": "keen_ears",
                "name": "Keen ears",
                "think_ms": 100,
                "sight": 4,
                "hearing": 3,
                "start": "patrol",
                "states": {
                  "patrol": { "do": "patrol", "to": [ { "state": "alert", "when": "behavior.foes_seen > 0" } ] },
                  "alert": { "do": "alert" }
                }
              },
              {
                "type": "area",
                "id": "wall_room",
                "name": "Wall room",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+",
                  "|  |     |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "wall_room",
                "area": "wall_room",
                "bodies": [
                  { "id": "party", "body": "tactics-rules:party", "party": true },
                  { "id": "listener", "body": "tactics-rules:warden", "at": [2, 0], "facing": "east", "behavior": "keen_ears" }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, TacticsMovementTests.Report(set));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 5UL);
        state.Area = rules.Find(DefinitionTypes.Area, "tactics-crawler:wall_room", out _)!;
        state.X = 0;
        state.Y = 0;
        state.Facing = Facing.East;
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Confirm wall blocks line of sight between listener and party.
        SightFact sight = Assert.Single(runner.Execute("sight listener party", DeterministicRandom.Shared).OfType<SightFact>());
        Assert.False(sight.Seen);

        // Yet within hearing radius (distance 2 <= 3), listener alerts on its first think tick!
        List<PlayFact> facts = runner.Execute("wait 200ms", DeterministicRandom.Shared);
        BehaviorStateFact transition = Assert.Single(facts.OfType<BehaviorStateFact>());
        Assert.Equal("listener", transition.Body);
        Assert.Equal("alert", transition.To);
    }

    [Fact]
    public void PartyDefeatHookRespawnsPartyWithRestoredTracksInsteadOfEnding()
    {
        using TempModules scratch = new();
        RespawnDomain respawn = new();
        DomainRegistry domains = TalesDomains.Build([respawn]);
        CampaignRunner runner = TacticsPartyDefeatTests.Start(scratch.Root, campaignExtra: null, domains: domains);

        List<PlayFact> facts = [.. runner.Execute("wait 5s", DeterministicRandom.Shared)];
        Assert.Equal(4, facts.OfType<MemberDownFact>().Count());
        Assert.False(runner.State.Ended);
        Assert.Empty(facts.OfType<EndedFact>());
        Assert.Equal(4, runner.State.Party.Count);
        Assert.All(runner.State.Party, member => Assert.Equal(member.Tracks["hp"].Max, member.Tracks["hp"].Current));
        Assert.Equal("phased-camp:sewer", runner.State.Area.QualifiedId);
        PartyDefeatedRaised raised = Assert.Single(respawn.Raised);
        Assert.Equal("respawned", raised.Outcome);
    }

    [Fact]
    public void TacticalActionsAndBodiesAndHudPanelsProjectToTheGameUi()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        modules.Write("tactics-rules/hud_panel.json", """
            [
              {
                "type": "timed_action",
                "id": "guarded_slash",
                "name": "Guarded Slash",
                "requires": "self.hp > 0",
                "windup_ms": 100,
                "commit_ms": 50,
                "effect_ms": 50,
                "recovery_ms": 100
              },
              {
                "type": "panel",
                "id": "squad_hud",
                "title": "Squad HUD",
                "source": "formation",
                "placement": "hud",
                "dock": "beside_log",
                "body": [
                  { "kind": "text", "text": "Formation: {name}" },
                  { "kind": "actions", "actions": [ { "label": "Status", "command": "formation" } ] }
                ]
              }
            ]
            """);
        string partyPath = Path.Combine(modules.Root, "tactics-rules", "body_party.json");
        if (File.Exists(partyPath))
        {
            File.WriteAllText(partyPath, File.ReadAllText(partyPath).Replace("\"tactics-rules:slash\"", "\"tactics-rules:slash\", \"tactics-rules:guarded_slash\""));
        }

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, TacticsMovementTests.Report(set));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 7UL);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Verify domain projection slices carry tactical actions and HUD panel placement.
        CampaignContext context = new(runner, null, []);
        JsonObject slice = runner.Rules.Domains.Slices.Single(s => s.Key == "tactics").Project(context)!.AsObject();
        JsonArray actions = slice["actions"]!.AsArray();
        Assert.NotEmpty(actions);
        Assert.Contains(actions.OfType<JsonObject>(), a => a["id"]!.GetValue<string>() == "slash" && a["command"]!.GetValue<string>() == "act slash all");

        JsonArray panels = runner.Rules.Domains.Slices.Single(s => s.Key == "panels").Project(context)!.AsArray();
        Assert.Contains(panels.OfType<JsonObject>(), p =>
            p["id"]!.GetValue<string>() == "tactics-rules:squad_hud"
            && p["placement"]?.GetValue<string>() == "hud"
            && p["dock"]?.GetValue<string>() == "beside_log");
        Assert.Contains(SkinLayout.Parts, part => part.Name == "dock_share");
        Assert.Empty(SkinLayout.Problems(new Dictionary<string, double> { ["dock_share"] = 0.42 }));
    }
}
