using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Persistence;
using Rusty.Engine.Testing;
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
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using Xunit;

namespace RustyTales.Tests;

/// <summary>Focused regressions for #11608: tactics lifecycle, phase-2 interrupts, formation cancellation, #11581 ally/self board casts, clock/hosting/input gating, and live observe.</summary>
public sealed class TacticsFollowupTests
{
    private sealed class CustomSliceDomain : ITalesDomain
    {
        public string Id => "custom-slice";
        public string Description => "Test domain with a custom projection slice.";

        public void Register(DomainRegistration domain) =>
            domain.ProjectionSlice(new ProjectionSlice("custom_slice", _ => new JsonObject { ["active"] = true }));
    }

    private sealed class DeclineTargetDomain : ITalesDomain
    {
        public string Id => "decline-target";
        public string Description => "Test domain whose tactics.select_target hook declines targets.";

        public void Register(DomainRegistration domain) =>
            domain.Hook(TacticsHooks.SelectTarget, "decline-target.none", "Always declines.", (_, _) => new SelectTargetAnswer(null));
    }

    [Fact]
    public void SteppedArea_InitializesTacticsOnBegin_AndTeleportSyncsOldAndNewAreas()
    {
        using TempModules scratch = new();
        RealTimeClockTests.WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "stepped" }, "formation": "phased-rules:rows2" """,
            archer: true);

        // Add a second non-tactical area so we can verify GameSession.Teleport clears the stale party body in the old area.
        string campFile = Path.Combine(scratch.Root, "phased-camp", "campaign.json");
        JsonArray campDefs = JsonNode.Parse(File.ReadAllText(campFile))!.AsArray();
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "area",
          "id": "sanctuary",
          "name": "Sanctuary",
          "map": [
            "+--+--+--+",
            "|        |",
            "+  +  +  +",
            "|        |",
            "+--+--+--+"
          ],
          "entries": { "start": { "at": [1, 1], "facing": "north" } }
        }
        """)!);
        File.WriteAllText(campFile, campDefs.ToJsonString());

        List<string> packs = new[] { "phased-rules", "phased-art", "phased-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" }));

            // Before any command or tick in a stepped area, tactics state and projection are already initialized.
            Assert.Equal(0, session.Runner!.State.Clock.Step);
            string hallId = session.Runner.State.Area.QualifiedId;
            TacticsState tactics = TacticsDomain.StateOf(session.Runner.State.Domains);
            Assert.True(tactics.Areas.ContainsKey(hallId));
            Assert.True(tactics.Areas[hallId].ContainsKey("party"));
            Assert.True(tactics.Areas[hallId].ContainsKey("skel_archer"));

            JsonObject projection = SessionProjection.Build(session);
            JsonObject tacticsSlice = Assert.IsType<JsonObject>(projection["slices"]!["tactics"]);
            JsonArray bodies = Assert.IsType<JsonArray>(tacticsSlice["bodies"]);
            Assert.Contains(bodies, b => b!["id"]!.GetValue<string>() == "party");
            Assert.Contains(bodies, b => b!["id"]!.GetValue<string>() == "skel_archer");

            // Teleporting out of the tactical area removes the stale party body from the old area.
            Definition sanctuary = session.Rules!.Find(DefinitionTypes.Area, "phased-camp:sanctuary", out _)!;
            Assert.True(session.Teleport(sanctuary, 1, 1, Facing.North));
            Assert.False(tactics.Areas[hallId].ContainsKey("party"));
            Assert.True(tactics.Areas[hallId].ContainsKey("skel_archer"));

            // Teleporting back re-places the party body at the new cell and facing.
            Definition hall = session.Rules.Find(DefinitionTypes.Area, hallId, out _)!;
            Assert.True(session.Teleport(hall, 1, 0, Facing.West));
            Assert.True(tactics.Areas[hallId].TryGetValue("party", out TacticalBody? partyBody));
            Assert.Equal((1, 0), (partyBody!.X, partyBody.Y));
            Assert.Equal(Facing.West, partyBody.Facing);
        });
    }

    [Fact]
    public void TimedActionPhase2_SkipsStrikeAndFormationEffectWhenEventTeleportsOrInterrupts()
    {
        using TempModules scratch = new();
        RealTimeClockTests.WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time" }, "formation": "phased-rules:rows2" """,
            archer: true);

        // Add a sanctuary area, a teleport event, and an aimed action whose phase-2 event teleports the party out before Strike.
        string campFile = Path.Combine(scratch.Root, "phased-camp", "campaign.json");
        JsonArray campDefs = JsonNode.Parse(File.ReadAllText(campFile))!.AsArray();
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "area",
          "id": "elsewhere",
          "name": "Elsewhere",
          "map": [
            "+--+--+",
            "|     |",
            "+--+--+"
          ],
          "entries": { "start": { "at": [0, 0], "facing": "north" } }
        }
        """)!);
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "event",
          "id": "blink_out",
          "kind": "teleport",
          "area": "elsewhere",
          "entry": "start"
        }
        """)!);
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "event",
          "id": "cut_self",
          "kind": "interrupt",
          "body": "party"
        }
        """)!);
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "timed_action",
          "id": "blink_shot",
          "name": "Blink Shot",
          "windup_ms": "20",
          "commit_ms": "20",
          "effect_ms": "20",
          "recovery_ms": "20",
          "event": "blink_out",
          "target": { "shape": "line", "range": 5 },
          "hit": [ { "op": "damage", "track": "phased-rules:hp", "amount": "5" } ]
        }
        """)!);
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "patch",
          "id": "add_blink_shot",
          "target_type": "body",
          "target": "phased-rules:probe_party",
          "set": { "actions": ["phased-rules:loose", "phased-camp:blink_shot"] }
        }
        """)!);
        File.WriteAllText(campFile, campDefs.ToJsonString());

        // First test: blink_shot's event teleports out of the tactical area -> no Strike (no BodyHitFact or ActionMissedFact).
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 42UL));
        runner.Begin(DeterministicRandom.Shared);
        string startAreaId = runner.State.Area.QualifiedId;
        List<PlayFact> startFacts = runner.Execute("act blink_shot Dax", DeterministicRandom.Shared);
        Assert.DoesNotContain(startFacts, fact => fact is RefusedFact);

        List<PlayFact> advanceFacts = runner.Advance(100, DeterministicRandom.Shared);
        Assert.Equal("phased-camp:elsewhere", runner.State.Area.QualifiedId);
        Assert.DoesNotContain(advanceFacts, fact => fact is BodyHitFact or ActionMissedFact);
        // Also verify teleport event cleaned up the stale party body in the old area.
        Assert.False(TacticsDomain.StateOf(runner.State.Domains).Areas[startAreaId].ContainsKey("party"));

        // Second test: formation change action whose phase-2 event interrupts the mover must not apply FormationEffect.
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "timed_action",
          "id": "cut_reform",
          "name": "Cut Reform",
          "windup_ms": "20",
          "commit_ms": "20",
          "effect_ms": "20",
          "recovery_ms": "20",
          "interruptible": ["windup", "commit", "effect"],
          "event": "cut_self"
        }
        """)!);
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "patch",
          "id": "use_cut_reform",
          "target_type": "formation",
          "target": "phased-rules:rows2",
          "set": { "change": "phased-camp:cut_reform" }
        }
        """)!);
        File.WriteAllText(campFile, campDefs.ToJsonString());

        ModuleSet set2 = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set2.IsValid, string.Join('\n', set2.Diagnostics.Select(d => d.ToString())));
        RuleSet rules2 = set2.Rules!;
        Definition campaign2 = rules2.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner2 = new(rules2, CampaignRunner.NewState(rules2, campaign2, CampaignRunner.StartingParty(rules2, campaign2)!, 42UL));
        runner2.Begin(DeterministicRandom.Shared);

        // Swap Alden and Dax; when the first mover enters phase 2, cut_self interrupts it before FormationEffect.
        Assert.DoesNotContain(runner2.Execute("formation place Alden back-right", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.DoesNotContain(runner2.Execute("formation execute", DeterministicRandom.Shared), f => f is RefusedFact);
        List<PlayFact> formFacts = runner2.Advance(1000, DeterministicRandom.Shared);
        Assert.DoesNotContain(formFacts.OfType<FormationChangeFact>(), f => f.Status == "done");
        Assert.Contains(formFacts.OfType<FormationChangeFact>(), f => f.Status == "cancelled");
    }

    [Fact]
    public void CancelledAndPartiallyFailedFormationChange_StopAllSiblingMovers()
    {
        // Part A: interrupting one mover cancels the re-forming AND stops sibling movers immediately.
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string skirmish = Path.Combine(modules.Root, "tactics-skirmish");

        (_, CampaignRunner runner) = TacticsMovementTests.Start(skirmish, modules.Root);
        // Swap Hale (front-center) and Pike (front-right) so both are movers in the formation change.
        Assert.DoesNotContain(runner.Execute("formation place hale front-right", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.DoesNotContain(runner.Execute("formation execute", DeterministicRandom.Shared), f => f is RefusedFact);

        TacticalBody partyBody = TacticsDomain.StateOf(runner.State.Domains).Areas[runner.State.Area.QualifiedId]["squad"];
        string haleId = runner.State.Party.Single(character => character.Name == "Hale").Id;
        string pikeId = runner.State.Party.Single(character => character.Name == "Pike").Id;
        Assert.NotNull(partyBody.Actors[haleId].Action);
        Assert.NotNull(partyBody.Actors[pikeId].Action);

        // Interrupt Hale mid-windup; Pike's sibling change action must also be cut short right away.
        List<PlayFact> cancelFacts = runner.Execute("interrupt Hale", DeterministicRandom.Shared);
        Assert.Contains(cancelFacts.OfType<FormationChangeFact>(), f => f.Status == "cancelled");
        Assert.Contains(cancelFacts.OfType<ActionInterruptedFact>(), f => f.Name == "Hale");
        Assert.Contains(cancelFacts.OfType<ActionInterruptedFact>(), f => f.Name == "Pike" && f.Cause == "order");
        Assert.Null(partyBody.Actors[haleId].Action);
        Assert.Null(partyBody.Actors[pikeId].Action);
        Assert.Null(runner.State.Domains.Get(TacticsFormations.Section).Change);

        // Part B: partial failure during StartFormationChange (mover 2 fails StartAction after mover 1 started) cancels mover 1 too.
        string formationsPath = Path.Combine(modules.Root, "tactics-rules", "formations.json");
        JsonArray formationDefs = JsonNode.Parse(File.ReadAllText(formationsPath))!.AsArray();
        // Make reform's windup_ms divide by zero for Pike (might 12, second mover) so StartAction throws ExpressionException after Hale (might 13) starts.
        JsonObject reform = formationDefs.OfType<JsonObject>().Single(d => (string?)d["type"] == "timed_action" && (string?)d["id"] == "reform");
        reform["windup_ms"] = "if self.might == 12 then 1 / 0 else 100";
        File.WriteAllText(formationsPath, formationDefs.ToJsonString());

        (_, CampaignRunner partialRunner) = TacticsMovementTests.Start(skirmish, modules.Root);
        Assert.DoesNotContain(partialRunner.Execute("formation place hale front-right", DeterministicRandom.Shared), f => f is RefusedFact);
        List<PlayFact> failFacts = partialRunner.Execute("formation execute", DeterministicRandom.Shared);
        Assert.Contains(failFacts, f => f is RefusedFact);
        Assert.Contains(failFacts.OfType<FormationChangeFact>(), f => f.Status == "cancelled");

        TacticalBody partialParty = TacticsDomain.StateOf(partialRunner.State.Domains).Areas[partialRunner.State.Area.QualifiedId]["squad"];
        Assert.Null(partialParty.Actors.GetValueOrDefault("Hale")?.Action);
        Assert.Null(partialParty.Actors.GetValueOrDefault("Pike")?.Action);
        Assert.Null(partialRunner.State.Domains.Get(TacticsFormations.Section).Change);
    }

    [Fact]
    public void ReadPlaces_PreservesPositionsOutsideFill_AndSelectTarget_FallsBackWhenNoHookAnswers()
    {
        // Part A: ReadPlaces validates against Positions (not just Fill).
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string membersPath = Path.Combine(modules.Root, "tactics-rules", "members.json");
        JsonArray memberDefs = JsonNode.Parse(File.ReadAllText(membersPath))!.AsArray();
        JsonObject wedge = memberDefs.OfType<JsonObject>().Single(d => (string?)d["type"] == "formation" && (string?)d["id"] == "brigand_wedge");
        // Add an extra valid position [0, 1] in positions, while fill only lists the original three positions.
        wedge["positions"]!.AsArray().Add(JsonNode.Parse("""{ "at": [0, 1], "label": "rear" }""")!);
        wedge["fill"] = JsonNode.Parse("[[0, -1], [-1, 0], [1, 0]]")!;
        File.WriteAllText(membersPath, memberDefs.ToJsonString());

        string skirmish = Path.Combine(modules.Root, "tactics-skirmish");
        string campaignFile = Path.Combine(skirmish, "campaign.json");
        JsonArray skirmishCamp = JsonNode.Parse(File.ReadAllText(campaignFile))!.AsArray();
        JsonObject campDef = skirmishCamp.OfType<JsonObject>().Single(d => (string?)d["type"] == "campaign");
        campDef["start"] = JsonNode.Parse("""{ "area": "bandit_yard", "entry": "gate" }""")!;
        File.WriteAllText(campaignFile, skirmishCamp.ToJsonString());

        (ModuleSet set, CampaignRunner runner) = TacticsMovementTests.Start(skirmish, modules.Root);
        TacticalBody brigands = TacticsDomain.StateOf(runner.State.Domains).Areas[runner.State.Area.QualifiedId]["brigands"];
        string firstMember = brigands.Places.Keys.First();
        brigands.Places[firstMember] = "0,1";

        byte[] saveJson = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(saveJson, "places-test.json", set, problems);
        Assert.NotNull(loaded);
        Assert.Empty(problems);
        Assert.Equal("0,1", TacticsDomain.StateOf(loaded!.Domains).Areas[runner.State.Area.QualifiedId]["brigands"].Places[firstMember]);

        // Part B: SelectTarget hook explicitly returning SelectTargetAnswer(null) declines target,
        // while an empty hook chain (no hook answering) falls back to byData.
        using TempModules targetScratch = new();
        RealTimeClockTests.WriteFixture(
            targetScratch.Root,
            campaignExtra: """ "clock": { "mode": "stepped" }, "formation": "phased-rules:rows2" """,
            archer: true);
        string phasedCamp = Path.Combine(targetScratch.Root, "phased-camp");

        DomainRegistry declineDomains = TalesDomains.Build([new DeclineTargetDomain()]);
        ModuleSet declinedSet = ModuleLoader.Load(phasedCamp, [targetScratch.Root], domains: declineDomains);
        Assert.True(declinedSet.IsValid, string.Join('\n', declinedSet.Diagnostics));
        Definition dCamp = declinedSet.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner declined = new(declinedSet.Rules, CampaignRunner.NewState(declinedSet.Rules, dCamp, CampaignRunner.StartingParty(declinedSet.Rules, dCamp)!, 42UL));
        declined.Begin(DeterministicRandom.Shared);
        TargetsFact declinedFact = Assert.Single(declined.Execute("targets loose Dax", DeterministicRandom.Shared).OfType<TargetsFact>());
        Assert.NotEmpty(declinedFact.Candidates);
        Assert.Null(declinedFact.Chosen);

        // With no hook answering TacticsHooks.SelectTarget, Select must fall back to byData rather than returning null.
        DomainRegistry noSelectHookRegistry = BuildRegistryWithoutSelectTargetHook();
        ModuleSet noHookSet = ModuleLoader.Load(phasedCamp, [targetScratch.Root], domains: noSelectHookRegistry);
        Assert.True(noHookSet.IsValid, string.Join('\n', noHookSet.Diagnostics));
        Definition camp = noHookSet.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner noHookRunner = new(noHookSet.Rules, CampaignRunner.NewState(noHookSet.Rules, camp, CampaignRunner.StartingParty(noHookSet.Rules, camp)!, 42UL));
        noHookRunner.Begin(DeterministicRandom.Shared);
        TargetsFact fallbackFact = Assert.Single(noHookRunner.Execute("targets loose Dax", DeterministicRandom.Shared).OfType<TargetsFact>());
        Assert.NotEmpty(fallbackFact.Candidates);
        Assert.Equal("skel_archer", fallbackFact.Chosen);
    }

    [Fact]
    public void TurnBasedCastAction_AllowsAllyAndSelfTargets_WhileStillBlockingCrossSideEnemiesBehindAllies()
    {
        using TempModules scratch = new();
        CampaignTests.Copy(Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "boards"), scratch.Root);
        string rulesPath = Path.Combine(scratch.Root, "board-rules", "rules.json");
        JsonArray defs = JsonNode.Parse(File.ReadAllText(rulesPath))!.AsArray();

        // Add cast: true ally and self actions to verify CombatRunner.Targets and BlockedByOwnSide never block own-side targets.
        defs.Add(JsonNode.Parse("""
        {
          "type": "action",
          "id": "cast_mend",
          "name": "Cast Mend",
          "target": "ally",
          "cost": { "action": 1 },
          "cast": true,
          "always": [ { "op": "heal", "track": "hp", "amount": "2" } ]
        }
        """)!);
        defs.Add(JsonNode.Parse("""
        {
          "type": "action",
          "id": "cast_focus",
          "name": "Cast Focus",
          "target": "self",
          "cost": { "action": 1 },
          "cast": true,
          "always": [ { "op": "heal", "track": "hp", "amount": "1" } ]
        }
        """)!);
        JsonObject scholar = defs.OfType<JsonObject>().Single(d => (string?)d["type"] == "class" && (string?)d["id"] == "scholar");
        JsonArray scholarActions = scholar["actions"]!.AsArray();
        scholarActions.Add(JsonNode.Parse("""{ "action": "cast_mend" }""")!);
        scholarActions.Add(JsonNode.Parse("""{ "action": "cast_focus" }""")!);
        File.WriteAllText(rulesPath, defs.ToJsonString());

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "board-camp"), [scratch.Root]);
        Assert.NotNull(set.Rules);
        Assert.All(set.Diagnostics, d => Assert.Equal("action.cast", d.Rule));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Create party: Ada, Brom, Cleo (front row 0,0; -1,0; 1,0) and Dov (back row 0,1 directly behind Ada).
        List<ModuleDiagnostic> charProblems = [];
        Dictionary<string, decimal> attrs = new() { ["power"] = 12 };
        List<Character> party = new[] { ("Ada", "board-rules:fighter"), ("Brom", "board-rules:fighter"), ("Cleo", "board-rules:fighter"), ("Dov", "board-rules:scholar") }
            .Select((entry, index) => CharacterRules.Create(rules, Character.StampsOf(set), new CreationRequest(entry.Item1, entry.Item2, null, Attributes: attrs), new DiceRoller(DeterministicRandom.Shared, (ulong)index + 1, entry.Item1), charProblems)!)
            .ToList();
        Assert.Empty(charProblems);

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, party, 1UL)) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);

        // Advance turns until Dov (standing at 0,1 directly behind Ada at 0,0) acts.
        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string adaId = obs.Combatants.Single(c => c.Name == "Ada").Id;
        string dovId = obs.Combatants.Single(c => c.Name == "Dov").Id;
        string raider1Id = obs.Combatants.Single(c => c.Name == "Raider 1").Id;
        for (int guard = 0; guard < 10 && obs.PendingDecision?.ActorId != dovId; guard++)
        {
            string actorId = obs.PendingDecision!.ActorId;
            CombatActionChoice brace = obs.PendingDecision.Actions.First(a => a.Name == "Brace");
            obs = runner.Fights.SubmitCombat(new CombatCommand.UseAction(actorId, brace.Id, [actorId]), DeterministicRandom.Shared).Observation;
        }

        Assert.Equal(dovId, obs.PendingDecision?.ActorId);

        // Same-side ally (Ada ahead of Dov) and self (Dov with Ada ahead) are legal targets on cast: true actions.
        CombatActionChoice castMend = obs.PendingDecision!.Actions.Single(a => a.Name == "Cast Mend");
        Assert.Contains(castMend.Targets, t => t.Id == adaId);

        CombatActionChoice castFocus = obs.PendingDecision.Actions.Single(a => a.Name == "Cast Focus");
        Assert.Contains(castFocus.Targets, t => t.Id == dovId);

        // Cross-side enemy cast (Strike): blocked by own front line (Ada/Brom/Cleo), so Raider 1 is not targetable.
        CombatActionChoice? strike = obs.PendingDecision.Actions.FirstOrDefault(a => a.Name == "Strike");
        Assert.True(strike is null || !strike.Targets.Any(t => t.Id == raider1Id));
    }

    [Fact]
    public void Guest_DoesNotAdvanceRealTimeClock_AndHoldsWorld_HoldsOnModalPromptsAndEnded()
    {
        using TempModules scratch = new();
        RealTimeClockTests.WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time" }, "formation": "phased-rules:rows2" """,
            archer: true);

        // Add a modal menu event and an end event to test HoldsWorld.
        string campFile = Path.Combine(scratch.Root, "phased-camp", "campaign.json");
        JsonArray campDefs = JsonNode.Parse(File.ReadAllText(campFile))!.AsArray();
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "event",
          "id": "modal_choice",
          "kind": "menu",
          "text": "Pause and decide.",
          "options": [ { "label": "Continue" } ]
        }
        """)!);
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "event",
          "id": "finish_now",
          "kind": "end",
          "text": "The drill concludes."
        }
        """)!);
        File.WriteAllText(campFile, campDefs.ToJsonString());

        List<string> packs = new[] { "phased-rules", "phased-art", "phased-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary MakeLibrary() => new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());

            GameSession leader = new(MakeLibrary());
            leader.Refresh();
            string bundle = Assert.Single(leader.Campaigns).Bundle;
            Run(leader, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" }));

            // Mirror leader's view onto a guest session.
            GameSession guest = new(MakeLibrary());
            guest.Refresh();
            using (JsonDocument viewDoc = JsonDocument.Parse(GameView.Of(leader).ToJsonString()))
            {
                guest.ShowView(engine, viewDoc.RootElement);
            }

            Assert.True(guest.Guest);
            Assert.True(guest.RunsRealTime);
            // Guest must never advance its local real-time clock.
            Assert.False(guest.AdvanceClock(engine, 15, 1.0 / 60.0));
            Assert.Equal(0, guest.Runner!.State.Clock.Step);

            // Fractional remainder must not accumulate while paused.
            Run(leader, engine, """{"action":"pause","paused":true}""");
            Assert.True(leader.HoldsWorld);
            // 1 frame at 1/60s = 16.666ms; if _hostSteps accumulated it while paused, 2 resumed frames would reach 50ms (2 steps) instead of 33ms (1 step).
            Assert.False(leader.AdvanceClock(engine, 1, 1.0 / 60.0));
            Run(leader, engine, """{"action":"pause","paused":false}""");
            Assert.False(leader.HoldsWorld);
            leader.AdvanceClock(engine, 2, 1.0 / 60.0);
            Assert.Equal(1, leader.Runner!.State.Clock.Step);

            // Modal prompt (menu) sets HoldsWorld = true and blocks AdvanceClock.
            long stepBeforeModal = leader.Runner.State.Clock.Step;
            Definition modalEvent = leader.Rules!.Find(DefinitionTypes.Event, "phased-camp:modal_choice", out _)!;
            Assert.True(leader.TriggerEvent(engine, modalEvent));
            Assert.True(leader.Runner.IsAwaitingInput());
            Assert.True(leader.HoldsWorld);
            Assert.False(leader.AdvanceClock(engine, 15, 1.0 / 60.0));
            Assert.Equal(stepBeforeModal, leader.Runner.State.Clock.Step);

            // Answering the modal prompt releases HoldsWorld.
            Run(leader, engine, """{"action":"play","command":"choose 1"}""");
            Assert.False(leader.Runner.IsAwaitingInput());
            Assert.False(leader.HoldsWorld);

            // Ended campaign holds the world.
            Definition endEvent = leader.Rules.Find(DefinitionTypes.Event, "phased-camp:finish_now", out _)!;
            Assert.True(leader.TriggerEvent(engine, endEvent));
            Assert.True(leader.Runner.State.Ended);
            Assert.True(leader.HoldsWorld);
        });
    }

    [Fact]
    public void DigitalKeyIntents_BlockedByOverlay_AndRoutedThroughRunForGuests()
    {
        using TempModules scratch = new();
        List<string> packs = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary MakeLibrary() => new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());

            GameSession session = new(MakeLibrary());
            session.Refresh();
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);

            (int startX, int startY, Facing startFacing) = (session.Runner!.State.X, session.Runner.State.Y, session.Runner.State.Facing);

            // While an overlay is open, digital movement, menu-choice, and inventory intents are ignored.
            session.SetOverlayOpen(true);
            Assert.False(GameCommands.Apply(session, engine, DigitalPress("party.forward")));
            Assert.False(GameCommands.Apply(session, engine, DigitalPress("party.left")));
            Assert.False(GameCommands.Apply(session, engine, DigitalPress("menu.choose-1")));
            Assert.False(GameCommands.Apply(session, engine, DigitalPress("party.inventory")));
            Assert.Equal((startX, startY, startFacing), (session.Runner.State.X, session.Runner.State.Y, session.Runner.State.Facing));
            Assert.Null(session.InventoryMember);

            // Closing the overlay lets digital key intents work again.
            session.SetOverlayOpen(false);
            Assert.True(GameCommands.Apply(session, engine, DigitalPress("party.left")));
            Assert.NotEqual(startFacing, session.Runner.State.Facing);

            // On a Guest session, digital key intents route through GameCommands.Run -> Outbox instead of mutating local Runner.
            GameSession guest = new(MakeLibrary());
            guest.Refresh();
            using (JsonDocument viewDoc = JsonDocument.Parse(GameView.Of(session).ToJsonString()))
            {
                guest.ShowView(engine, viewDoc.RootElement);
            }

            Facing guestFacingBefore = guest.Runner!.State.Facing;
            Assert.Empty(guest.Outbox);
            Assert.True(GameCommands.Apply(guest, engine, DigitalPress("party.right")));
            Assert.Equal(guestFacingBefore, guest.Runner.State.Facing);
            JsonElement queued = Assert.Single(guest.Outbox);
            Assert.Equal("play", queued.GetProperty("action").GetString());
            Assert.Equal("right", queued.GetProperty("command").GetString());
        });
    }

    [Fact]
    public void LiveObserve_RecognizesModularAndCustomSlices_AndSummaryIncludesClockAndTactics()
    {
        using TempModules scratch = new();
        RealTimeClockTests.WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "stepped" }, "formation": "phased-rules:rows2" """,
            archer: true);
        List<string> packs = new[] { "phased-rules", "phased-art", "phased-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        DomainRegistry domains = TalesDomains.Build([new CustomSliceDomain()]);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList(), domains: domains);
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            session.Refresh();

            // On Title screen, slices no campaign projects yet come back null and are listed as absent.
            DebugCommandResult titleObs = debug.Observe("tactics,panels,formation,floorItems,pits,plates,vignette,cursorMode,custom_slice");
            Assert.True(titleObs.Succeeded, titleObs.Message);
            using (JsonDocument doc = JsonDocument.Parse(titleObs.Message))
            {
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("tactics").ValueKind);
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("panels").ValueKind);
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("formation").ValueKind);
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("custom_slice").ValueKind);
            }

            // Open the stepped tactical campaign and verify summary includes clock and tactics, and custom_slice is live.
            string bundle = Assert.Single(session.Campaigns).Bundle;
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" }));

            DebugCommandResult summary = debug.Observe("summary");
            Assert.True(summary.Succeeded, summary.Message);
            using (JsonDocument doc = JsonDocument.Parse(summary.Message))
            {
                Assert.Equal("stepped", doc.RootElement.GetProperty("clock").GetProperty("mode").GetString());
                JsonElement tactics = doc.RootElement.GetProperty("slices").GetProperty("tactics");
                Assert.Equal(JsonValueKind.Object, tactics.ValueKind);
                Assert.True(tactics.GetProperty("bodies").GetArrayLength() >= 2);
                JsonElement nonParty = tactics.GetProperty("bodies").EnumerateArray().First(b => !b.GetProperty("party").GetBoolean());
                Assert.True(nonParty.GetProperty("inSight").GetBoolean());
                Assert.True(nonParty.GetProperty("distance").GetDouble() > 0);
                Assert.False(string.IsNullOrWhiteSpace(nonParty.GetProperty("bearing").GetString()));
            }

            DebugCommandResult customObs = debug.Observe("custom_slice");
            Assert.True(customObs.Succeeded, customObs.Message);
            using (JsonDocument doc = JsonDocument.Parse(customObs.Message))
            {
                Assert.True(doc.RootElement.GetProperty("slices").GetProperty("custom_slice").GetProperty("active").GetBoolean());
            }
        });
    }

    private static void Run(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument doc = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, doc.RootElement);
    }

    private static ProductInputEvent DigitalPress(string intent) =>
        new(
            InputEventKind.DirectDigital,
            InputEdge.Pressed,
            default, default, default, default, default, default, default, default,
            InputValueKind.Digital,
            default,
            InputProvenance.DirectUi,
            default, default, default,
            1f, 0f,
            default, default,
            Encoding.UTF8.GetBytes(intent),
            default, default);

    private static DomainRegistry BuildRegistryWithoutSelectTargetHook()
    {
        DomainRegistry registry = TalesDomains.Build([]);
        ((List<Hook>)registry.Hooks).RemoveAll(hook => hook.Id == "tactics.select_target.data");
        return registry;
    }
}
