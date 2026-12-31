using RustyTales.Core.Domains;
using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;

using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;

namespace RustyTales.Tests;

public sealed class TempleTests
{
    [Fact]
    public void PaidServicesChooseOneMemberClampHealingRemoveConditionsAndResume()
    {
        using TempModules modules = new();
        string campaign = Fixture(modules);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);
        var party = ShopTests.Party(modules, campaign, set);
        var condition = set.Rules!.Find(DefinitionTypes.Condition, "ill", out _)!;
        party[1].ActiveConditions.Apply(condition);
        party[0].Tracks["hit_points"].Current = 0;
        party[1].Tracks["hit_points"].Current = 1;
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, set.Rules.Find(DefinitionTypes.Campaign, "tale", out _)!, party, 1));
        party = [.. runner.State.Party];
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Assert.IsType<TempleFact>(runner.Begin(new EngineRandom(engine.Random)).Last());
            foreach (string command in new[] { "forward", "serve 0 1", "serve 1 0", "serve 5 1", "buy 1" })
            {
                Assert.IsType<RefusedFact>(Assert.Single(runner.Execute(command, new EngineRandom(engine.Random))));
            }

            party.ForEach(character => character.Balances["gold"] = 0);
            Assert.IsType<RefusedFact>(Assert.Single(runner.Execute("serve 1 2", new EngineRandom(engine.Random))));
            Assert.Equal(1, party[1].Tracks["hit_points"].Current);
            party[0].Balances["gold"] = 1;
            party[1].Balances["gold"] = 1;
            runner.Execute("serve 1 2", new EngineRandom(engine.Random));
            Assert.Equal(0, party[0].Balances["gold"]);
            Assert.Equal(0, party[1].Balances["gold"]);
            Assert.Equal(party[1].Tracks["hit_points"].Max, party[1].Tracks["hit_points"].Current);
            Assert.Equal(0, party[0].Tracks["hit_points"].Current);
            runner.Execute("serve 2 2", new EngineRandom(engine.Random));
            Assert.Empty(party[1].Conditions);
            List<ModuleDiagnostic> problems = [];
            CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save", set, problems)!;
            Assert.Empty(problems);
            Assert.Equal("shrine", TempleDomain.StateOf(restored.Domains).Open!.Id);
            Assert.Empty(restored.Party[1].Conditions);
            Assert.Contains(new CampaignRunner(set.Rules, restored).Execute("leave", new EngineRandom(engine.Random)), fact => fact is TextFact { Text: "Safe travels." });
        });
    }

    [Fact]
    public void PaidServiceOperationReadsLivePartySizeForHealingAndPayment()
    {
        using TempModules modules = new();
        string campaign = Fixture(modules);
        modules.Write("tale/shrine.json", """
            { "type": "event", "id": "shrine", "kind": "temple", "text": "Welcome.",
              "services": [{ "label": "Mend the party", "cost": "party_size() * 2", "currency": "rules:gold",
                "operations": [{ "op": "heal", "track": "rules:hit_points", "amount": "party_size()" }] }] }
            """);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);
        List<Character> party = ShopTests.Party(modules, campaign, set);
        party[0].Tracks["hit_points"].Current = 1;
        CampaignState state = CampaignRunner.NewState(set.Rules!, set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!, party, 1);
        party = [.. state.Party];
        CampaignRunner runner = new(set.Rules!, state);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            runner.Begin(new EngineRandom(engine.Random));
            decimal before = party.Sum(member => member.Balances["gold"]);
            Assert.Equal(4, runner.Temple.Snapshot()!.Services[0].Prices[0]);
            List<PlayFact> facts = runner.Execute("serve 1 1", new EngineRandom(engine.Random));
            Assert.Contains(facts, fact => fact is TextFact { Text: "A receives Mend the party for 4 gold." });
            Assert.Equal(before - 4, party.Sum(member => member.Balances["gold"]));
            Assert.Equal(3, party[0].Tracks["hit_points"].Current);
        });
    }

    [Theory]
    [InlineData("{ \"op\": \"heal\", \"amount\": \"1\" }", ".track")]
    [InlineData("{ \"op\": \"damage\", \"amount\": \"1\" }", ".op")]
    [InlineData("{ \"op\": \"heal\", \"amount\": \"1\", \"track\": \"rules:hit_points\", \"to\": \"target\" }", ".to")]
    public void InvalidServiceOperationsHaveAuthoringDiagnostics(string operation, string suffix)
    {
        using TempModules modules = new();
        string campaign = Fixture(modules);
        modules.Write("tale/shrine.json", "{ \"type\": \"event\", \"id\": \"shrine\", \"kind\": \"temple\", \"text\": \"Hi\", \"services\": [{ \"label\": \"Bad\", \"cost\": \"0\", \"currency\": \"rules:gold\", \"operations\": [" + operation + "] }] }");
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Contains(set.Diagnostics, problem => problem.JsonPath == "$.services[0].operations[0]" + suffix && problem.Module == "tale" && problem.File!.EndsWith("shrine.json", StringComparison.Ordinal));
    }

    [Fact]
    public void CliServicesHaveAGoldenTranscript()
    {
        using TempModules modules = new();
        string campaign = Fixture(modules);
        modules.Write("services.script", "serve 1 1\nserve 2 1\nstatus\nleave\n");
        Golden.Verify("fixture-temple-play.txt", CliTranscript.Run(modules.Root,
            ["character", "make", "--module", campaign, "--modules", ".", "--class", "warrior", "--race", "folk", "--name", "A", "--seed", "1", "--out", "a.json"],
            ["play", "--campaign", campaign, "--modules", ".", "--party", "a.json", "--seed", "1", "--script", "services.script"]));
    }

    internal static string Fixture(TempModules modules)
    {
        string campaign = ShopTests.Fixture(modules);
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 }, "intro": "shrine" }""");
        modules.Write("rules/ill.json", """{ "type": "condition", "id": "ill", "name": "Ill", "modifiers": [] }""");
        modules.Write("tale/shrine.json", """{ "type": "event", "id": "shrine", "kind": "temple", "text": "Welcome to the shrine.", "services": [{ "label": "Mend", "cost": "self.level * 2", "currency": "rules:gold", "operations": [{ "op": "heal", "track": "rules:hit_points", "amount": "100" }] }, { "label": "Cure", "cost": "0", "currency": "rules:gold", "operations": [{ "op": "remove_condition", "condition": "rules:ill" }] }], "next": "farewell" }""");
        return campaign;
    }
}
