using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>What characters do for others, and where a shop's goods and money are kept (#12111).</summary>
public sealed class ServicesTests
{
    private const string Smith = "sv-camp.forge.smith";
    private const string Apprentice = "sv-camp.forge.apprentice";
    private const string Counter = "object:sv-camp:forge@counter";

    /// <summary>Walkthrough 2 of the character model, with its substitute, in two rulesets that share nothing.</summary>
    [Theory]
    [InlineData("classic", "ogre")]
    [InlineData("fate-condensed", "thug")]
    public void AnApprenticeCoversTheCounterWhenTheSmithLeaves(string ruleset, string body)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, ruleset, body);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        CampaignRunner runner = Start(set);
        Assert.Equal("Smith offers Forge goods, mend. Use one with `service <name> <service>`.", Do(runner, "service"));

        // The smith sells one of the two horseshoes on the counter: the goods and the money change there, once.
        Do(runner, "service smith forge goods");
        Assert.Equal(["Horseshoe x2"], Offered(runner));
        Do(runner, "buy 1");
        Assert.Equal(["Horseshoe x1"], Offered(runner));
        Assert.Equal((14m, 26m), (Till(runner), runner.State.Party[0].Balances["coin"]));
        Assert.Equal("horseshoe", Assert.Single(runner.State.Inventory.Copies.Concat(runner.State.Party[0].Pack.Copies)).Item.Id);
        Do(runner, "leave");

        // She leaves with the party, with her own tools and what she was told, and nobody sells anything.
        Do(runner, "confide");
        Do(runner, "hire");
        Assert.Equal([Smith], runner.State.Party.Skip(1).Select(member => member.Id));
        Assert.Equal("hammer", Assert.Single(Who(runner, Smith).Pack.Copies).Item.Id);
        Assert.Contains("nobody nearby offers a service", Do(runner, "service"), StringComparison.Ordinal);

        // Her apprentice takes over the same counter, with the trade but not the mending.
        Do(runner, "cover");
        runner = Reload(set, runner);
        Assert.Equal("Apprentice offers Forge goods. Use one with `service <name> <service>`.", Do(runner, "service"));
        Do(runner, "service forge goods");
        Assert.Equal(["Horseshoe x1"], Offered(runner));
        runner = Reload(set, runner);
        Assert.Equal(["Horseshoe x1"], Offered(runner));

        // What the party sells lies on the counter, and is paid from the till.
        string sold = Do(runner, "sell 1");
        Assert.True(Offered(runner) is ["Horseshoe x2"], sold);
        Assert.Equal((12m, 28m), (Till(runner), runner.State.Party[0].Balances["coin"] + runner.State.Party[1].Balances.GetValueOrDefault("coin")));
        Do(runner, "leave");

        Assert.Equal("true false", Do(runner, "remembered"));
        Assert.Equal("trade on object:sv-camp:forge@counter with 2 horseshoes", Do(runner, "offers"));
        Assert.Empty(Who(runner, Apprentice).Pack.Copies);
        Assert.Equal(2, runner.State.Characters.AllCharacters.All.Count(character => character.Id.StartsWith("sv-camp.forge.", StringComparison.Ordinal)));
    }

    [Fact]
    public void AShopCannotPayMoreThanItsTillHoldsOrSellWhatIsGone()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, "classic", "ogre");
        CampaignRunner runner = Start(set);
        Do(runner, "service smith forge goods");
        Do(runner, "buy 1");
        Do(runner, "buy 1");
        Assert.Empty(Offered(runner));

        // A script takes nearly all the money from the counter.
        Do(runner, "leave");
        Do(runner, "rob");
        Do(runner, "service smith forge goods");
        Assert.Contains("this shop has 1 coin left", Do(runner, "sell 1"), StringComparison.Ordinal);
        Assert.Equal(1m, Till(runner));
    }

    [Fact]
    public void AServiceThatIsOffIsRefusedHoweverItIsReached()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, "classic", "ogre");
        CampaignRunner runner = Start(set);
        Do(runner, "close");

        // Her conversation leads to the shop too.
        Assert.Contains("Smith doesn't offer Forge goods now", Do(runner, "talk smith"), StringComparison.Ordinal);
        Assert.Null(runner.Shop.Snapshot());
        Assert.Contains("nobody nearby offers 'forge goods'", Do(runner, "service forge goods"), StringComparison.Ordinal);
        Assert.Contains("has no service 'dance'; it has trade, mend", Do(runner, "dance"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "trade": { "event": "forge_shop", "stock": "object:shelf" } }""", ".services.offers.trade.stock", "has no object 'shelf'")]
    [InlineData("""{ "trade": { "event": "forge_shop", "stock": "the counter" } }""", ".services.offers.trade.stock", "names no place goods are kept")]
    [InlineData("""{ "mend": { "event": "mend", "till": "own" } }""", ".services.offers.mend.till", "Only a shop event has a till")]
    [InlineData("""{ "talk": { "event": "mend" } }""", ".services.offers.talk", "talk is services.talk")]
    public void WhatIsWrongWithAServiceIsReportedWhereItIsWritten(string offers, string path, string message)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, "classic", "ogre", offers);
        ModuleDiagnostic problem = Assert.Single(set.Diagnostics);
        Assert.Equal("character.services", problem.Rule);
        Assert.EndsWith(path, problem.JsonPath, StringComparison.Ordinal);
        Assert.Contains(message, problem.Message, StringComparison.Ordinal);
    }

    private static Character Who(CampaignRunner runner, string id) => runner.State.Characters.AllCharacters.Find(id)!;

    /// <summary>The money on the forge's counter.</summary>
    private static decimal Till(CampaignRunner runner) => runner.State.Features.ObjectStates["sv-camp:forge@counter"].Balances!["coin"];

    private static string[] Offered(CampaignRunner runner) =>
        [.. runner.Shop.Snapshot()!.Stock.Select(offer => $"{offer.Item.Name} x{offer.Remaining}")];

    private static string Do(CampaignRunner runner, string command) =>
        string.Join('\n', runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact is TextFact said ? said.Text : fact.Describe()));

    private static CampaignRunner Start(ModuleSet set)
    {
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
        Assert.Empty(problems);
        return new CampaignRunner(set.Rules!, state!);
    }

    /// <summary>A first-party ruleset with a currency added, since Fate has none and only a ruleset may add one.</summary>
    internal static void CopyWithCoin(TempModules scratch, string ruleset)
    {
        string copy = Path.Combine(scratch.Root, ruleset);
        foreach (string file in Directory.EnumerateFiles(Path.Combine(Rules.RepositoryRoot, "modules", ruleset), "*", SearchOption.AllDirectories))
        {
            string to = Path.Combine(copy, Path.GetRelativePath(Path.Combine(Rules.RepositoryRoot, "modules", ruleset), file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }

        scratch.Write($"{ruleset}/coin.json", """{ "type": "currency", "id": "coin", "name": "Coin" }""");
        if (ruleset == "fate-condensed")
        {
            scratch.Write($"{ruleset}/economy.json", """{ "type": "economy", "id": "standard", "sell_fraction": 0.5 }""");
        }
    }

    private static ModuleSet Load(
        TempModules scratch,
        string ruleset,
        string body,
        string offers = """{ "trade": { "event": "forge_shop", "name": "Forge goods", "stock": "object:counter" }, "mend": { "event": "mend" } }""")
    {
        CopyWithCoin(scratch, ruleset);

        scratch.Module("sv-art", "assets");
        string campaignPath = scratch.Module("sv-camp", "campaign", requires: TempModules.Require(ruleset, "^0.1.0") + ", " + TempModules.Require("sv-art", "^0.1.0"));
        scratch.Manifest("sv-camp", $$"""
            { "format": 1, "id": "sv-camp", "kind": "campaign", "version": "0.1.0", "title": "Forge",
              "requires": [{ "id": "{{ruleset}}", "version": "^0.1.0" }, { "id": "sv-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/forge.ts"] } }
            """);
        scratch.Write("sv-camp/scripts/out/forge.js", $$"""
            const smith = "{{Smith}}", apprentice = "{{Apprentice}}";
            command("confide", () => op({ op: "run_event", event: "sv-camp:tell" }));
            command("hire", () => op({ op: "run_event", event: "sv-camp:hire" }));
            command("cover", () => op({ op: "set_service", character: apprentice, service: "trade", on: true }));
            command("close", () => op({ op: "set_service", character: smith, service: "trade", on: false }));
            command("dance", () => op({ op: "set_service", character: smith, service: "dance", on: true }));
            command("remembered", () => say(`${expr(`memory_flag('${smith}', 'secret')`)} ${expr(`memory_flag('${apprentice}', 'secret')`)}`));
            command("offers", () => say(character(apprentice).services.all.map(one => `${one.id} ${one.on ? "on" : "off"} ${one.stock} with ${items_in(one.stock).length} horseshoes`).join(", ")));
            command("rob", () => {
              const left = expr("balance_at('{{Counter}}', 'coin')");
              op({ op: "apply", do: { op: "take_currency", currency: "{{ruleset}}:coin", amount: String(left - 1), place: "{{Counter}}" } });
            });
            """);
        scratch.Write("sv-camp/camp.json", $$"""
            [
              { "type": "item", "id": "horseshoe", "name": "Horseshoe", "kind": "gear", "cost": 4, "currency": "{{ruleset}}:coin", "weight": 1 },
              { "type": "item", "id": "hammer", "name": "Hammer", "kind": "gear", "cost": 9, "currency": "{{ruleset}}:coin", "weight": 1 },
              { "type": "event", "id": "forge_shop", "kind": "shop", "text": "The forge.", "items": [], "buying": { "fraction": 0.5, "currency": "{{ruleset}}:coin" } },
              { "type": "event", "id": "mend", "kind": "text", "text": "Mended." },
              { "type": "event", "id": "tell", "kind": "set_memory", "who": "{{Smith}}", "key": "secret", "value": "true" },
              { "type": "event", "id": "hire", "kind": "join", "character": "forge.smith" },
              {
                "type": "area", "id": "forge", "name": "Forge",
                "map": ["+--+--+--+--+--+", "|              |", "+--+--+--+--+--+"],
                "characters": [
                  { "id": "smith", "extends": "{{ruleset}}:{{body}}", "name": "Smith", "position": { "at": [1, 0] },
                    "belongings": { "pack": ["hammer"] },
                    "services": { "talk": "forge_shop", "offers": {{offers}} } },
                  { "id": "apprentice", "name": "Apprentice", "position": { "at": [3, 0] },
                    "services": { "offers": { "trade": { "event": "forge_shop", "name": "Forge goods", "on": false, "stock": "object:counter" } } } }
                ],
                "objects": [{ "id": "counter", "name": "Counter", "at": [2, 0], "items": ["horseshoe", "horseshoe"], "balances": { "coin": 10 } }],
                "entries": { "start": { "at": [2, 0], "facing": "east" } }
              },
              { "type": "character", "id": "hero", "extends": "{{ruleset}}:{{body}}", "name": "Hero", "belongings": { "balances": { "coin": 30 } } },
              {
                "type": "campaign", "id": "camp", "name": "Forge",
                "start": { "area": "forge", "entry": "start" }, "party": { "min": 1, "max": 3 }, "inventory": { "shared": false }, "starting_party": ["hero"]
              }
            ]
            """);
        return ModuleLoader.Load(campaignPath, [scratch.Root]);
    }
}
