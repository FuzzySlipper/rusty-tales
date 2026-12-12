using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>Focused regressions for #11610: dynamic CommandList/HostVerbs, optional-domain safety, unhandled event kinds, and domain SetCheck gating.</summary>
public sealed class CoreHygieneFollowupTests
{
    private sealed class AlwaysWarnSetCheckDomain : ITalesDomain
    {
        public string Id => "custom-setcheck";
        public string Description => "Test domain with a SetCheck that emits a marker diagnostic.";

        public void Register(DomainRegistration domain) =>
            domain.SetCheck("custom-setcheck.check", (definitions, report) =>
            {
                IDefinition? first = definitions.OfType("campaign").FirstOrDefault();
                if (first is not null)
                {
                    report(new ModuleDiagnostic("custom.setcheck", "custom domain SetCheck ran.", first.Module, first.File, "$.id"));
                }
            });
    }

    private sealed class UnhandledEventKindDomain : ITalesDomain
    {
        public string Id => "unhandled-event-kind";
        public string Description => "Test domain that declares an event kind with no Run handler.";

        public void Register(DomainRegistration domain) =>
            domain.Kind(new DefinitionKind(
                "event",
                new DefinitionType(
                    "mystery",
                    "Event kind without a Run handler.",
                    [new Field("text", new TextKind(), false, "Optional text.")],
                    """{ "type": "event", "id": "m", "kind": "mystery" }"""),
                Run: null));
    }

    private static string WriteMinimalCampaign(TempModules modules, string? extraRules = null, string? extraCampaign = null, string? scriptsField = null)
    {
        Rules.WriteSmallRuleset(modules);
        if (extraRules is not null)
        {
            modules.Write("rules/extra.json", extraRules);
        }

        modules.Module("art", "assets");
        string scriptsJson = scriptsField is null ? "" : $",\n  {scriptsField}";
        string campaign = modules.Manifest("tale", $$"""
            {
              "format": 1,
              "id": "tale",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "tale",
              "requires": [{{TempModules.Require("rules", "*")}}, {{TempModules.Require("art", "*")}}],
              "provenance": "Test fixture."{{scriptsJson}}
            }
            """);
        modules.Write("tale/hall.json", """
            {
              "type": "area",
              "id": "hall",
              "name": "Hall",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } }
            }
            """);
        modules.Write("rules/creation.json", """
            {
              "type": "character-creation",
              "id": "c",
              "name": "C",
              "attributes": ["str"],
              "attribute_roll": "10",
              "assignment": "in-order"
            }
            """);
        modules.Write("tale/campaign.json", """
            {
              "type": "campaign",
              "id": "tale",
              "name": "Tale",
              "start": { "area": "hall", "entry": "in" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["keeper"]
            }
            """);
        modules.Write("tale/keeper.json", """
            {
              "type": "npc",
              "id": "keeper",
              "character": {
                "name": "Keeper",
                "creation": "rules:c",
                "levels": [{ "class": "rules:warrior", "gain": 8 }],
                "experience": 0,
                "attributes": { "str": 10 },
                "tracks": { "hit_points": { "current": 8, "max": 8 } },
                "balances": {},
                "equipment": [],
                "conditions": []
              }
            }
            """);
        if (extraCampaign is not null)
        {
            modules.Write("tale/extra.json", extraCampaign);
        }

        return campaign;
    }

    [Fact]
    public void CommandListFor_And_HostVerbsFor_ReflectRegisteredDomains_AndExcludeGhostVerbs()
    {
        IReadOnlySet<string> defaultVerbs = CampaignRunner.HostVerbs;
        string defaultList = CampaignRunner.CommandList;

        // Dead ghost verbs are gone from both HostVerbs and CommandList.
        foreach (string ghost in new[] { "attack", "shoot", "quick", "strike", "fight" })
        {
            Assert.DoesNotContain(ghost, defaultVerbs);
        }

        // Registered domain verbs that were previously missing from CommandList are now present.
        foreach (string expected in new[] { "deposit", "withdraw", "step", "dodge", "turn", "strafe", "bodies", "ready", "targets", "sight", "formation", "interrupt", "buy", "sell" })
        {
            Assert.Contains(expected, defaultVerbs);
            Assert.Contains(expected, defaultList, StringComparison.Ordinal);
        }

        // Custom registry without ShopDomain drops shop verbs from both HostVerbsFor and CommandListFor.
        DomainRegistry withoutShop = DomainRegistry.Build(
            TalesDomains.BuiltIn.Where(domain => domain is not ShopDomain).ToList(),
            TalesDomains.DefaultWorld);
        IReadOnlySet<string> customVerbs = CampaignRunner.HostVerbsFor(withoutShop);
        string customList = CampaignRunner.CommandListFor(withoutShop);
        Assert.DoesNotContain("buy", customVerbs);
        Assert.DoesNotContain("sell", customVerbs);
        Assert.DoesNotContain("buy <item>", customList, StringComparison.Ordinal);

        // PanelsDomain rejects dead ghost verbs instead of accepting them via a stale HostVerbs set.
        using TempModules panelScratch = new();
        string panelCamp = WriteMinimalCampaign(panelScratch, extraCampaign: """
            {
              "type": "panel",
              "id": "bad_panel",
              "title": "Bad",
              "source": "vault",
              "body": [{ "kind": "actions", "actions": [{ "label": "Attack", "command": "attack" }] }]
            }
            """);
        ModuleSet panelSet = ModuleLoader.Load(panelCamp, []);
        Assert.Contains(panelSet.Diagnostics, d => d.Rule == "panel.command" && d.Message.Contains("attack", StringComparison.Ordinal));

        // A script module can register previously ghost-blocked verb "strike", and can also register "buy" when ShopDomain is absent.
        using TempModules scriptScratch = new();
        string scriptCamp = WriteMinimalCampaign(scriptScratch, scriptsField: """ "scripts": { "files": ["scripts/verbs.ts"] } """);
        scriptScratch.Write("tale/scripts/verbs.ts", """
            command("strike", () => {});
            command("buy", () => {});
            """);
        scriptScratch.Write("tale/scripts/out/verbs.js", """
            command("strike", () => {});
            command("buy", () => {});
            """);
        ModuleSet defaultScriptSet = ModuleLoader.Load(scriptCamp, []);
        Assert.DoesNotContain(defaultScriptSet.Diagnostics, d => d.Rule == "script.command-taken" && d.Message.Contains("strike", StringComparison.Ordinal));
        Assert.Contains(defaultScriptSet.Diagnostics, d => d.Rule == "script.command-taken" && d.Message.Contains("buy", StringComparison.Ordinal));

        ModuleSet customScriptSet = ModuleLoader.Load(scriptCamp, [], domains: withoutShop);
        Assert.True(customScriptSet.Diagnostics.Count == 0, string.Join("\n", customScriptSet.Diagnostics));
    }

    [Fact]
    public void OptionalDomainOmission_DoesNotThrow_OnFeaturesTacticsTavernOrEquipmentIdentify()
    {
        DomainRegistry minimal = DomainRegistry.Build(
            TalesDomains.BuiltIn
                .Where(domain => domain is not FeaturesDomain
                    and not TacticsDomain
                    and not TavernDomain
                    and not ShopDomain)
                .ToList(),
            TalesDomains.DefaultWorld);

        using TempModules scratch = new();
        string camp = WriteMinimalCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(camp, [], domains: minimal);
        Assert.True(set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics));

        RuleSet rules = set.Rules!;
        Definition tale = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, tale, CampaignRunner.StartingParty(rules, tale)!, seed: 7);

        // CampaignState.Features falls back to empty instead of throwing KeyNotFoundException.
        Assert.Empty(state.Features.OpenedDoors);
        Assert.Empty(state.Features.ExploredCells);

        // Save round-trip works without TacticsDomain or TavernDomain registered.
        string saved = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> loadDiagnostics = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "save.json", set, loadDiagnostics);
        Assert.NotNull(loaded);
        Assert.Empty(loadDiagnostics);

        CampaignRunner runner = new(rules, loaded!);

        // Status, leave, and identify execute cleanly without TavernDomain or ShopDomain.
        IReadOnlyList<PlayFact> statusFacts = runner.Execute("status", DeterministicRandom.Shared);
        Assert.NotEmpty(statusFacts);

        IReadOnlyList<PlayFact> leaveFacts = runner.Execute("leave", DeterministicRandom.Shared);
        RefusedFact leaveRefusal = Assert.Single(leaveFacts.OfType<RefusedFact>());
        Assert.Contains("nothing open to leave", leaveRefusal.Reason, StringComparison.Ordinal);

        IReadOnlyList<PlayFact> identifyFacts = runner.Execute("identify", DeterministicRandom.Shared);
        Assert.Single(identifyFacts.OfType<RefusedFact>());

        // CampaignContext.StartAction returns a clean refusal instead of throwing when TacticsDomain is omitted.
        CampaignContext context = new(runner, null, []);
        string? startRefusal = context.StartAction("Keeper", "rules:attack");
        Assert.NotNull(startRefusal);
        Assert.Contains("tactical", startRefusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnhandledEventKind_ThrowsInsteadOfSilentlyEndingCampaign()
    {
        DomainRegistry withMystery = TalesDomains.Build([new UnhandledEventKindDomain()]);

        using TempModules scratch = new();
        string camp = WriteMinimalCampaign(scratch, extraCampaign: """
            [
              {
                "type": "event",
                "id": "mystery_evt",
                "kind": "mystery",
                "text": "Should throw."
              },
              {
                "type": "event",
                "id": "fin",
                "kind": "end",
                "text": "The chronicle closes."
              }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(camp, [], domains: withMystery);
        Assert.True(set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics));

        RuleSet rules = set.Rules!;
        Definition tale = rules.OfType(DefinitionTypes.Campaign).Single();

        // An event kind with no Run handler and no built-in case throws instead of silently ending the campaign.
        CampaignState badState = CampaignRunner.NewState(rules, tale, CampaignRunner.StartingParty(rules, tale)!, seed: 5);
        CampaignRunner badRunner = new(rules, badState);
        List<PlayFact> badFacts = [];
        CampaignContext badContext = new(badRunner, new DiceRoller(DeterministicRandom.Shared, 5, "test.event"), badFacts);
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => badContext.RunEvent("tale:mystery_evt"));
        Assert.Contains("mystery", ex.Message, StringComparison.Ordinal);
        Assert.False(badState.Ended);
        Assert.DoesNotContain(badFacts, f => f is EndedFact);

        // Explicit "end" kind still ends the campaign and emits EndedFact.
        CampaignState endState = CampaignRunner.NewState(rules, tale, CampaignRunner.StartingParty(rules, tale)!, seed: 5);
        CampaignRunner endRunner = new(rules, endState);
        List<PlayFact> endFacts = [];
        CampaignContext endContext = new(endRunner, new DiceRoller(DeterministicRandom.Shared, 5, "test.event"), endFacts);
        Assert.Null(endContext.RunEvent("tale:fin"));
        Assert.True(endState.Ended);
        Assert.Single(endFacts.OfType<EndedFact>());
    }

    [Fact]
    public void RuleSetBuilder_RunsDomainSetChecks_AlongsideNonFatalBuiltInDiagnostics()
    {
        DomainRegistry withCustomCheck = TalesDomains.Build([new AlwaysWarnSetCheckDomain()]);

        // Clean indexing + reference resolution, but an invalid expression type in a derived stat:
        // both the built-in expression diagnostic AND the custom domain SetCheck must report.
        using TempModules nonFatalScratch = new();
        string nonFatalCamp = WriteMinimalCampaign(nonFatalScratch, extraRules: """
            {
              "type": "derived",
              "id": "bad_expr",
              "name": "Bad Expr",
              "value": "true + 1"
            }
            """);
        ModuleSet nonFatalSet = ModuleLoader.Load(nonFatalCamp, [], domains: withCustomCheck);
        Assert.Contains(nonFatalSet.Diagnostics, d => d.Rule.StartsWith("expression.", StringComparison.Ordinal));
        Assert.Contains(nonFatalSet.Diagnostics, d => d.Rule == "custom.setcheck");

        // Broken reference fails reference resolution: domain SetChecks remain gated off so they don't see unresolved refs.
        using TempModules brokenRefScratch = new();
        string brokenRefCamp = WriteMinimalCampaign(brokenRefScratch, extraCampaign: """
            {
              "type": "event",
              "id": "broken",
              "kind": "text",
              "text": "Hi",
              "next": "tale:missing_event"
            }
            """);
        ModuleSet brokenRefSet = ModuleLoader.Load(brokenRefCamp, [], domains: withCustomCheck);
        Assert.Contains(brokenRefSet.Diagnostics, d => d.Rule == "reference.not-found");
        Assert.DoesNotContain(brokenRefSet.Diagnostics, d => d.Rule == "custom.setcheck");
    }
}
