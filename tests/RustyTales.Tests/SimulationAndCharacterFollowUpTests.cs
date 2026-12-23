using System.Text;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Trace;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #12212 (repeated settle_moment pass budget), #12221 (quiet character bookkeeping,
/// off-map noticeability, and silent operations), and #12222 (character.recovered event and group.news).
/// </summary>
public sealed class SimulationAndCharacterFollowUpTests
{
    private static readonly ITalesRandom Random = DeterministicRandom.Shared;

    [Fact]
    public void SettleMoment_MoreThan100TimesAtSameInstant_Succeeds_AndSaveReloadPreservesIt()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WritePostFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules!, CampaignRunner.NewState(set.Rules!, campaign, CampaignRunner.StartingParty(set.Rules!, campaign)!, 1));
        runner.Begin(Random);
        runner.Execute("found", Random);

        for (int i = 0; i < 60; i++)
        {
            List<PlayFact> step = runner.Execute("deliver", Random);
            Assert.False(runner.TimeStopped, $"Time unexpectedly stopped on deliver #{i + 1}: {string.Join(" | ", step.Select(f => f.Describe()))}");
        }

        // Save and reload in the middle, then settle 60 more times at the same moment (120 total).
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "mid.save.json", set, problems);
        Assert.NotNull(loaded);
        Assert.Empty(problems);

        CampaignRunner resumed = new(set.Rules!, loaded!);
        for (int i = 0; i < 60; i++)
        {
            List<PlayFact> step = resumed.Execute("deliver", Random);
            Assert.False(resumed.TimeStopped, $"Time unexpectedly stopped after reload on deliver #{61 + i}: {string.Join(" | ", step.Select(f => f.Describe()))}");
        }

        List<PlayFact> heard = resumed.Execute("heard", Random);
        Assert.Contains(heard, f => f.Describe().Contains("The town has heard 120.", StringComparison.Ordinal));
    }

    [Fact]
    public void SettleMoment_InfiniteLoopInsideSingleSettle_StillStopsAt100Passes_AcrossSaveReload()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WritePingPongFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();

        // Straight through: two groups replying forever inside one settle_moment must stop at 100 passes.
        CampaignRunner runner = new(set.Rules!, CampaignRunner.NewState(set.Rules!, campaign, CampaignRunner.StartingParty(set.Rules!, campaign)!, 1));
        runner.Begin(Random);
        runner.Execute("found", Random);
        List<PlayFact> looped = runner.Execute("loop", Random);
        Assert.True(runner.TimeStopped);
        Assert.Contains(looped, f => f.Describe().Contains("didn't settle in 100 passes", StringComparison.Ordinal));

        // After settling several normal moments and saving/reloading, an infinite loop inside one settle_moment still stops at 100.
        CampaignRunner runner2 = new(set.Rules!, CampaignRunner.NewState(set.Rules!, campaign, CampaignRunner.StartingParty(set.Rules!, campaign)!, 1));
        runner2.Begin(Random);
        runner2.Execute("found", Random);
        for (int i = 0; i < 15; i++)
        {
            runner2.Execute("ping-once", Random);
        }

        Assert.False(runner2.TimeStopped);
        string saved = SaveFile.ToJson(runner2.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "mid.save.json", set, problems);
        Assert.NotNull(loaded);
        Assert.Empty(problems);

        CampaignRunner resumed = new(set.Rules!, loaded!);
        List<PlayFact> loopedAfterReload = resumed.Execute("loop", Random);
        Assert.True(resumed.TimeStopped);
        Assert.Contains(loopedAfterReload, f => f.Describe().Contains("didn't settle in 100 passes", StringComparison.Ordinal));
    }

    [Fact]
    public void QuietCharacterBookkeeping_AndOffMapWounds_StayOutOfOrdinaryPlay_ButRemainInTraces()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteFolkFixture(scratch);
        LoadCompiled(scratch, campDir, rulesDir);

        string scriptPath = Path.Combine(scratch.Root, "quiet.script");
        File.WriteAllText(scriptPath, "found\nrecord\ndirect\nfell\nmend\ncreate-hidden\nplace-hidden\nsilent-party-wound\n");

        string tracePath = Path.Combine(scratch.Root, "quiet.trace.jsonl");
        (int normalCode, string normalOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "1",
            "--script", scriptPath,
            "--trace-out", tracePath);
        Assert.Equal(0, normalCode);

        // Ordinary play output must NOT print script character data, claims, off-map placement, off-map wounds/heals,
        // off-map character creation, or silent party wounds.
        Assert.DoesNotContain("person of", normalOut, StringComparison.Ordinal);
        Assert.DoesNotContain("is directed by", normalOut, StringComparison.Ordinal);
        Assert.DoesNotContain("is on no map", normalOut, StringComparison.Ordinal);
        Assert.DoesNotContain("Mira loses", normalOut, StringComparison.Ordinal);
        Assert.DoesNotContain("Mira regains", normalOut, StringComparison.Ordinal);
        Assert.DoesNotContain("Scout", normalOut, StringComparison.Ordinal);
        Assert.DoesNotContain("Hero loses", normalOut, StringComparison.Ordinal);

        // Script's own say() lines still show in ordinary play.
        Assert.Contains("character.down ar-folk.mira", normalOut, StringComparison.Ordinal);
        Assert.Contains("character.recovered ar-folk.mira", normalOut, StringComparison.Ordinal);

        // All bookkeeping and silent/off-map facts MUST still be present in the canonical trace.
        TraceDocument trace = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(tracePath));
        List<TraceFactRecord> allFacts = trace.Steps.SelectMany(s => s.Facts).ToList();
        Assert.Contains(allFacts, f => f.Kind == "script_character_data");
        Assert.Contains(allFacts, f => f.Kind == "claim");
        Assert.Contains(allFacts, f => f.Kind == "character_placed");
        Assert.Contains(allFacts, f => f.Kind == "character_created");
        Assert.Contains(allFacts, f => f.Kind == "damage" && f.Text.Contains("Mira loses", StringComparison.Ordinal));
        Assert.Contains(allFacts, f => f.Kind == "heal" && f.Text.Contains("Mira regains", StringComparison.Ordinal));
        Assert.Contains(allFacts, f => f.Kind == "damage" && f.Text.Contains("Hero loses", StringComparison.Ordinal));

        // Verbose play ALSO surfaces them.
        (int verboseCode, string verboseOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "1",
            "--script", scriptPath,
            "--verbose");
        Assert.Equal(0, verboseCode);
        Assert.Contains("person of ar-folk.mira", verboseOut, StringComparison.Ordinal);
        Assert.Contains("is directed by", verboseOut, StringComparison.Ordinal);
        Assert.Contains("Mira loses", verboseOut, StringComparison.Ordinal);
    }

    [Fact]
    public void CharacterRecovered_AndGroupNewsRecovered_FireOnceAcrossHealReviveConditionAndSaveReload()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteFolkFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules!, CampaignRunner.NewState(set.Rules!, campaign, CampaignRunner.StartingParty(set.Rules!, campaign)!, 1));
        runner.Begin(Random);
        runner.Execute("found", Random);
        runner.Execute("direct", Random);

        // 1. Healing someone who was never down raises nothing.
        List<PlayFact> healStanding = runner.Execute("mend", Random);
        Assert.DoesNotContain(healStanding, f => f.Describe().Contains("character.recovered", StringComparison.Ordinal));

        // 2. Knock Mira down, then save and reload while she is down.
        List<PlayFact> fell = runner.Execute("fell", Random);
        Assert.Contains(fell, f => f.Describe().Contains("character.down ar-folk.mira", StringComparison.Ordinal));
        Assert.Contains(runner.Execute("state", Random), f => f.Describe().Contains("down=true", StringComparison.Ordinal));

        string savedWhileDown = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedWhileDown), "down.save.json", set, problems);
        Assert.NotNull(reloadedState);
        Assert.Empty(problems);

        CampaignRunner resumed = new(set.Rules!, reloadedState!);

        // 3. Heal after reload -> raises character.recovered once and delivers group.news "recovered".
        List<PlayFact> mended = resumed.Execute("mend", Random);
        Assert.Single(mended, f => f.Describe().Contains("character.recovered ar-folk.mira", StringComparison.Ordinal));
        Assert.Contains(resumed.Execute("state", Random), f => f.Describe().Contains("down=false", StringComparison.Ordinal));

        resumed.Execute("settle", Random);
        List<PlayFact> settled = resumed.Execute("news", Random);
        Assert.Contains(settled, f => f.Describe().Contains("news=down:1,recovered:1", StringComparison.Ordinal));

        // 4. Healing again now that she is up raises nothing more.
        List<PlayFact> mendAgain = resumed.Execute("mend", Random);
        Assert.DoesNotContain(mendAgain, f => f.Describe().Contains("character.recovered", StringComparison.Ordinal));

        // 5. Kill Mira outright and revive her -> raises character.died, then character.recovered on revive.
        List<PlayFact> killed = resumed.Execute("slay", Random);
        Assert.Contains(killed, f => f.Describe().Contains("character.died ar-folk.mira", StringComparison.Ordinal));
        List<PlayFact> revived = resumed.Execute("raise-mira", Random);
        Assert.Single(revived, f => f.Describe().Contains("character.recovered ar-folk.mira", StringComparison.Ordinal));

        // 6. Knock Mira down with a defeating condition and remove it -> raises character.down, then character.recovered.
        List<PlayFact> stunned = resumed.Execute("stun", Random);
        Assert.Contains(stunned, f => f.Describe().Contains("character.down ar-folk.mira", StringComparison.Ordinal));
        List<PlayFact> unstunned = resumed.Execute("unstun", Random);
        Assert.Single(unstunned, f => f.Describe().Contains("character.recovered ar-folk.mira", StringComparison.Ordinal));

        // 7. Non-systemic duration_ms expiry on a directed character raises character.recovered and group.news "recovered" once (R12222-1).
        resumed.Execute("direct", Random);
        resumed.Execute("settle", Random);
        List<PlayFact> timedStun = resumed.Execute("stun-timed", Random);
        Assert.Contains(timedStun, f => f.Describe().Contains("character.down ar-folk.mira", StringComparison.Ordinal));
        List<PlayFact> waited = resumed.Execute("wait 2s", Random);
        Assert.Single(waited, f => f.Describe().Contains("character.recovered ar-folk.mira", StringComparison.Ordinal));
        resumed.Execute("settle", Random);
        List<PlayFact> newsAfterExpiry = resumed.Execute("news", Random);
        Assert.Contains(newsAfterExpiry, f => f.Describe().Contains("news=down:2,recovered:2", StringComparison.Ordinal));

        // Healing after timed expiry raises nothing more.
        List<PlayFact> mendAfterExpiry = resumed.Execute("mend", Random);
        Assert.DoesNotContain(mendAfterExpiry, f => f.Describe().Contains("character.recovered", StringComparison.Ordinal));
    }

    [Fact]
    public void RuleTriggeredDeath_StaysQuietForOffMapAndExplicitlySilentWounds_WhileRemainingInTraceAndVerbose()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteFolkFixture(scratch, deadRule: "self.hp <= 0");
        LoadCompiled(scratch, campDir, rulesDir);

        string scriptPath = Path.Combine(scratch.Root, "lethal.script");
        File.WriteAllText(scriptPath, "found\ndirect\nfell\nsilent-lethal-party\n");
        string tracePath = Path.Combine(scratch.Root, "lethal.trace.jsonl");

        (int normalCode, string normalOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "1",
            "--script", scriptPath,
            "--trace-out", tracePath);
        Assert.Equal(0, normalCode);

        // Ordinary play must NOT announce rule-triggered death for off-map Mira or silently wounded Hero (R12221-1).
        Assert.DoesNotContain("Mira loses", normalOut, StringComparison.Ordinal);
        Assert.DoesNotContain("Mira dies", normalOut, StringComparison.Ordinal);
        Assert.DoesNotContain("Hero loses", normalOut, StringComparison.Ordinal);
        Assert.DoesNotContain("Hero dies", normalOut, StringComparison.Ordinal);

        // Canonical trace MUST preserve both died facts.
        TraceDocument trace = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(tracePath));
        List<TraceFactRecord> allFacts = trace.Steps.SelectMany(s => s.Facts).ToList();
        Assert.Contains(allFacts, f => f.Kind == "died" && f.Text.Contains("Mira dies.", StringComparison.Ordinal));
        Assert.Contains(allFacts, f => f.Kind == "died" && f.Text.Contains("Hero dies.", StringComparison.Ordinal));

        // Verbose output MUST preserve both died facts too.
        (int verboseCode, string verboseOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "1",
            "--script", scriptPath,
            "--verbose");
        Assert.Equal(0, verboseCode);
        Assert.Contains("Mira dies.", verboseOut, StringComparison.Ordinal);
        Assert.Contains("Hero dies.", verboseOut, StringComparison.Ordinal);

        // A silent nonlethal hit followed by a visible lethal hit in the same apply list must keep the first hit
        // quiet while printing both the visible lethal hit and "Hero dies." (R12221-2).
        string mixedScriptPath = Path.Combine(scratch.Root, "mixed-lethal.script");
        File.WriteAllText(mixedScriptPath, "mixed-silent-then-visible-lethal\n");
        (int mixedCode, string mixedOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "1",
            "--script", mixedScriptPath);
        Assert.Equal(0, mixedCode);
        Assert.DoesNotContain("Hero loses 2 health", mixedOut, StringComparison.Ordinal);
        Assert.Contains("Hero loses 18 health (0 left).", mixedOut, StringComparison.Ordinal);
        Assert.Contains("Hero dies.", mixedOut, StringComparison.Ordinal);
    }

    private static ModuleSet LoadCompiled(TempModules scratch, string campDir, string rulesDir)
    {
        (int rulesCode, string rulesOut) = CampaignTests.Run(scratch, "module", "validate", rulesDir, "--modules", scratch.Root);
        Assert.True(rulesCode == 0, rulesOut);
        (int campCode, string campOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", scratch.Root);
        Assert.True(campCode == 0, campOut);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        return set;
    }

    private static string WriteMinimalRules(TempModules scratch, string deadRule = "never")
    {
        string artDir = Path.Combine(scratch.Root, "ar-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
        {
          "format": 1,
          "id": "ar-art",
          "kind": "assets",
          "version": "0.1.0",
          "title": "AR Art",
          "requires": [],
          "provenance": "Test fixture."
        }
        """);

        string rulesDir = Path.Combine(scratch.Root, "ar-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "ar-rules",
          "kind": "ruleset",
          "version": "0.1.0",
          "title": "AR Rules",
          "requires": [],
          "provenance": "Test fixture."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), $$"""
        [
          { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "20" },
          { "type": "condition", "id": "ko", "name": "Knocked Out" },
          {
            "type": "combat",
            "id": "fight",
            "name": "Fight",
            "round_seconds": 3,
            "track": "hp",
            "defeated": "self.hp <= 0 or self.condition.ko",
            "dead": "{{deadRule}}",
            "initiative": "1d10",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "combat",
            "budget": [{ "id": "action", "per_turn": 1 }]
          }
        ]
        """);
        return rulesDir;
    }

    private static (string CampDir, string RulesDir) WritePostFixture(TempModules scratch)
    {
        string rulesDir = WriteMinimalRules(scratch);
        string campDir = Path.Combine(scratch.Root, "ar-post");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "ar-post",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "AR Post",
          "requires": [{ "id": "ar-rules", "version": "^0.1.0" }, { "id": "ar-art", "version": "^0.1.0" }],
          "provenance": "Test fixture.",
          "scripts": {
            "files": ["scripts/post.ts"],
            "simulations": {
              "towns": {
                "state": { "record": { "news": "number" } },
                "message": { "record": { "news": "number" } }
              }
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
        [
          { "type": "campaign", "id": "campaign", "name": "Post", "start": { "area": "hall", "entry": "door" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] },
          { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } } },
          { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "door": { "at": [0, 0], "facing": "east" } } }
        ]
        """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "post.ts"), """
        simulation("towns", {
          wake: (group) => ({ state: { news: group.state.news + group.messages.reduce((sum, { message }) => sum + message.news, 0) } }),
        });

        command("found", () => { op({ op: "start_group", simulation: "towns", group: "ford", state: { news: 0 } }); });
        command("deliver", () => { send({ simulation: "towns", group: "ford", message: { news: 1 } }); op({ op: "settle_moment" }); });
        command("heard", () => { say(`The town has heard ${group_state("towns", "ford")!.news}.`); });
        """);
        return (campDir, rulesDir);
    }

    private static (string CampDir, string RulesDir) WritePingPongFixture(TempModules scratch)
    {
        string rulesDir = WriteMinimalRules(scratch);
        string campDir = Path.Combine(scratch.Root, "ar-ping");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "ar-ping",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "AR Ping",
          "requires": [{ "id": "ar-rules", "version": "^0.1.0" }, { "id": "ar-art", "version": "^0.1.0" }],
          "provenance": "Test fixture.",
          "scripts": {
            "files": ["scripts/ping.ts"],
            "simulations": {
              "echo": {
                "state": { "record": { "count": "number" } },
                "message": { "record": { "bounce": "boolean", "to": "string" } }
              }
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
        [
          { "type": "campaign", "id": "campaign", "name": "Ping", "start": { "area": "hall", "entry": "door" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] },
          { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } } },
          { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "door": { "at": [0, 0], "facing": "east" } } }
        ]
        """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "ping.ts"), """
        simulation("echo", {
          wake: (group) => {
            for (const entry of group.messages) {
              if (entry.message.bounce) {
                send({ simulation: "echo", group: entry.message.to, message: { bounce: true, to: group.id } });
              }
            }
            return { state: { count: group.state.count + group.messages.length } };
          },
        });

        command("found", () => {
          op({ op: "start_group", simulation: "echo", group: "a", state: { count: 0 } });
          op({ op: "start_group", simulation: "echo", group: "b", state: { count: 0 } });
        });
        command("ping-once", () => {
          send({ simulation: "echo", group: "a", message: { bounce: false, to: "b" } });
          op({ op: "settle_moment" });
        });
        command("loop", () => {
          send({ simulation: "echo", group: "a", message: { bounce: true, to: "b" } });
          op({ op: "settle_moment" });
        });
        """);
        return (campDir, rulesDir);
    }

    private static (string CampDir, string RulesDir) WriteFolkFixture(TempModules scratch, string deadRule = "never")
    {
        string rulesDir = WriteMinimalRules(scratch, deadRule);
        string campDir = Path.Combine(scratch.Root, "ar-folk");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "ar-folk",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "AR Folk",
          "requires": [{ "id": "ar-rules", "version": "^0.1.0" }, { "id": "ar-art", "version": "^0.1.0" }],
          "provenance": "Test fixture.",
          "scripts": {
            "files": ["scripts/folk.ts"],
            "character_data": {
              "person": { "type": { "record": { "household": "string" } }, "default": { "household": "" } }
            },
            "simulations": {
              "towns": {
                "state": { "record": { "down": "number", "recovered": "number" } },
                "message": { "record": { "ping": "number" } }
              }
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
        [
          { "type": "campaign", "id": "campaign", "name": "Folk", "clock": { "mode": "stepped", "step_ms": 500 }, "start": { "area": "hall", "entry": "door" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] },
          { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } } },
          { "type": "character", "id": "mira", "name": "Mira", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } } },
          { "type": "party", "id": "neighbors", "name": "The neighbors", "together": false, "members": [{ "character": "mira" }] },
          { "type": "character", "id": "scout_def", "name": "Scout", "vitals": { "tracks": { "hp": { "current": 15, "max": 15 } } } },
          { "type": "area", "id": "hall", "name": "Hall", "clock": { "mode": "stepped" }, "map": ["+--+", "|  |", "+--+"], "entries": { "door": { "at": [0, 0], "facing": "east" } } },
          { "type": "area", "id": "vault", "name": "Vault", "clock": { "mode": "stepped" }, "map": ["+--+", "|  |", "+--+"], "entries": { "door": { "at": [0, 0], "facing": "east" } } }
        ]
        """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "folk.ts"), """
        const MIRA = "ar-folk.mira";

        simulation("towns", {
          wake: (group) => {
            let down = group.state.down;
            let recovered = group.state.recovered;
            for (const news of group.news) {
              if (news.kind === "down") down++;
              if (news.kind === "recovered") recovered++;
            }
            return { state: { down, recovered } };
          },
        });

        command("found", () => { op({ op: "start_group", simulation: "towns", group: "ford", state: { down: 0, recovered: 0 } }); });
        command("record", () => { set_character_data(MIRA, "person", { household: "reed" }); });
        command("direct", () => { op({ op: "claim", character: MIRA, simulation: "towns", group: "ford", position: null }); });
        command("fell", () => { op({ op: "apply", creature: MIRA, do: { op: "damage", amount: "99" } }); });
        command("mend", () => { op({ op: "apply", creature: MIRA, do: { op: "heal", track: "ar-rules:hp", amount: "5" } }); });
        command("slay", () => { op({ op: "apply", creature: MIRA, do: { op: "kill" } }); });
        command("raise-mira", () => { op({ op: "apply", creature: MIRA, do: { op: "revive", track: "ar-rules:hp", amount: "5" } }); });
        command("stun", () => { op({ op: "apply", creature: MIRA, do: { op: "apply_condition", condition: "ar-rules:ko" } }); });
        command("stun-timed", () => { op({ op: "apply", creature: MIRA, do: { op: "apply_condition", condition: "ar-rules:ko", duration_ms: "1000" } }); });
        command("unstun", () => { op({ op: "apply", creature: MIRA, do: { op: "remove_condition", condition: "ar-rules:ko" } }); });
        command("create-hidden", () => { op({ op: "create_character", definition: "ar-folk:scout_def", key: "s1", position: null }); });
        command("place-hidden", () => { op({ op: "set_position", character: character_id("ar-folk:scout_def", "s1"), position: { area: "ar-folk:vault", at: [0, 0] } }); });
        command("silent-party-wound", () => { op({ op: "apply", creature: "ar-folk.hero", silent: true, do: { op: "damage", amount: "2" } }); });
        command("silent-lethal-party", () => { op({ op: "apply", creature: "ar-folk.hero", do: { op: "damage", amount: "99", silent: true } }); });
        command("mixed-silent-then-visible-lethal", () => {
          op({
            op: "apply",
            creature: "ar-folk.hero",
            operations: [
              { op: "damage", amount: "2", silent: true },
              { op: "damage", amount: "99" },
            ],
          });
        });
        command("state", () => { say(`down=${character(MIRA).vitals.down}`); });
        command("settle", () => { op({ op: "settle_moment" }); });
        command("news", () => {
          const st = group_state("towns", "ford")!;
          say(`news=down:${st.down},recovered:${st.recovered}`);
        });

        on("character.down", ({ character: who }) => { say(`character.down ${who}`); });
        on("character.died", ({ character: who }) => { say(`character.died ${who}`); });
        on("character.recovered", ({ character: who }) => { say(`character.recovered ${who}`); });
        """);
        return (campDir, rulesDir);
    }
}
