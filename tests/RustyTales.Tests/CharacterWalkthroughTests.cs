using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>The character model's walkthroughs that need no other people's fixtures, played from start to end (#12104).</summary>
public sealed class CharacterWalkthroughTests
{
    private const string Mira = "wk-camp.porter.mira";

    /// <summary>Walkthrough 5, for one porter without her crew: hurt once, robbed of what she carries, on no map, and back as she was.</summary>
    [Theory]
    [InlineData("classic", "ogre", "hit_points")]
    [InlineData("fate-condensed", "thug", "physical_stress")]
    public void AWoundedPorterLeavesTheMapAndComesBackAsSheWas(string ruleset, string body, string track)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, ruleset, body, track);
        Do(runner, "make mira forge 2");
        Do(runner, "make tomas cellar 1");
        Do(runner, "make idle -");
        Do(runner, "load");
        Assert.Equal("wk-camp:gate", Say(runner, "holds mira"));
        decimal unhurt = Health(runner, Mira, track);

        // One pulse hurts her once, and nobody who isn't there.
        Do(runner, "pulse");
        Assert.Equal(unhurt - 1, Health(runner, Mira, track));
        Assert.Equal((unhurt, unhurt), (Health(runner, "wk-camp.porter.tomas", track), Health(runner, "wk-camp.porter.idle", track)));
        Do(runner, "daze");
        Assert.Equal("dazed", Say(runner, "state mira"));

        // The gate goes from her pack to the floor, and stays there when she is gone.
        Do(runner, "unload");
        Do(runner, "away mira");
        runner = Reload(set, runner);
        Assert.Equal(("null", "", "wk-camp:gate"), (Say(runner, "where mira"), Say(runner, "holds mira"), Say(runner, "floor")));
        Assert.Equal(unhurt - 1, Health(runner, Mira, track));
        Do(runner, "pulse");
        Assert.Equal(unhurt - 1, Health(runner, Mira, track));

        // What was to run out on the way has, and nothing else has changed.
        Do(runner, "hours 2");
        runner = Reload(set, runner);
        Do(runner, "send mira cellar 0");
        Assert.Equal(("wk-camp:cellar 0", "", "", "wk-camp:gate"), (Say(runner, "where mira"), Say(runner, "state mira"), Say(runner, "holds mira"), Say(runner, "floor")));
        Assert.Equal(unhurt - 1, Health(runner, Mira, track));
        Assert.Equal(3, runner.State.Characters.AllCharacters.All.Count(character => character.Template?.Id == "porter"));
    }

    /// <summary>Walkthrough 7: people made before anyone has seen the forge are the ones found there, whoever else was made and in whatever order.</summary>
    [Fact]
    public void TheForgeIsFoundWithWhoeverIsHomeAndNobodyTwice()
    {
        List<(string Ids, decimal Reed, decimal Marsh)> outcomes = [];
        foreach (string order in new[] { "make-wolf;make reed forge 2;make marsh forge 3", "make reed forge 2;make marsh forge 3;make-wolf" })
        {
            using TempModules scratch = new();
            (ModuleSet set, CampaignRunner runner) = Start(scratch, "wk-rules", "", "hp", start: "cellar");
            foreach (string command in order.Split(';'))
            {
                Do(runner, command);
            }

            Assert.Equal("wk-camp:forge 3", Say(runner, "where marsh"));
            Do(runner, "away marsh");
            runner = Reload(set, runner);
            Assert.False(TacticsDomain.StateOf(runner.State.Domains).Areas.ContainsKey("wk-camp:forge"));

            Do(runner, "go");
            Do(runner, "wait 1s");
            Assert.Equal("wk-camp.forge.smith wk-camp.porter.reed", Say(runner, "here"));
            Assert.Equal(["party", "wk-camp.forge.smith", "wk-camp.porter.reed"], TacticsDomain.StateOf(runner.State.Domains).Areas["wk-camp:forge"].Keys);
            Assert.Equal("null", Say(runner, "where marsh"));
            Assert.Equal("reed marsh", Say(runner, "households"));
            outcomes.Add((
                string.Join(' ', runner.State.Characters.AllCharacters.All.Select(character => character.Id).Order(StringComparer.Ordinal)),
                Health(runner, "wk-camp.porter.reed", "hp"),
                Health(runner, "wk-camp.porter.marsh", "hp")));
        }

        Assert.Equal(outcomes[0], outcomes[1]);
        Assert.Equal("wk-camp.forge.smith wk-camp.hero wk-camp.porter.marsh wk-camp.porter.reed wk-camp.wolf.grey", outcomes[0].Ids);
    }

    private static decimal Health(CampaignRunner runner, string id, string track) => runner.State.Characters.AllCharacters.Find(id)!.Tracks[track].Current!.Value;

    private static void Do(CampaignRunner runner, string command)
    {
        foreach (PlayFact fact in runner.Execute(command, DeterministicRandom.Shared))
        {
            Assert.False(fact is ScriptRefusedFact or ScriptFailedFact or RefusedFact, $"{command}: {fact.Describe()}");
        }
    }

    private static string Say(CampaignRunner runner, string command) =>
        string.Join('\n', runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact is ScriptSaidFact said ? said.Text : fact.Describe()));

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
        Assert.Empty(problems);
        return new CampaignRunner(set.Rules!, state!);
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string ruleset, string body, string track, string start = "forge")
    {
        bool own = ruleset == "wk-rules";
        if (own)
        {
            scratch.Module(ruleset, "ruleset");
            scratch.Write($"{ruleset}/rules.json", """
                [
                  { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
                  { "type": "currency", "id": "coin", "name": "Coin" },
                  { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
                  { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "100" },
                  {
                    "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 3, "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                    "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                    "budget": [{ "id": "action", "per_turn": 1 }]
                  }
                ]
                """);
        }
        else
        {
            ServicesTests.CopyWithCoin(scratch, ruleset);
        }

        scratch.Write($"{ruleset}/fire.json", $$"""{ "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "{{track}}" }""");
        string extends = own ? "" : $"\"extends\": \"{ruleset}:{body}\", ";
        string health = own ? "\"4d20\"" : "{ \"current\": 3, \"max\": 3 }";
        scratch.Module("wk-art", "assets");
        string campaignPath = scratch.Module("wk-camp", "campaign", requires: TempModules.Require(ruleset, "^0.1.0") + ", " + TempModules.Require("wk-art", "^0.1.0"));
        scratch.Manifest("wk-camp", $$"""
            { "format": 1, "id": "wk-camp", "kind": "campaign", "version": "0.1.0", "title": "Works",
              "requires": [{ "id": "{{ruleset}}", "version": "^0.1.0" }, { "id": "wk-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/works.ts"],
                "character_data": { "home": { "type": { "record": { "household": "string" } }, "default": { "household": "" } } } } }
            """);
        scratch.Write("wk-camp/scripts/out/works.js", $$"""
            const id = (word) => `wk-camp.porter.${word}`;
            command("make", (words) => op({ op: "create_character", definition: "wk-camp:porter", key: words[1], data: { home: { household: words[1] } },
              ...(words[2] === "-" ? {} : { position: { area: `wk-camp:${words[2]}`, at: [Number(words[3]), 0] } }) }));
            command("make-wolf", () => op({ op: "create_character", definition: "wk-camp:wolf", key: "grey" }));
            command("load", () => op({ op: "apply", creature: id("mira"), do: { op: "give_item", item: "wk-camp:gate" } }));
            command("pulse", () => {
              for (const near of world.nearby([2, 0], 1, { kinds: ["character"] })) op({ op: "deliver_stimulus", stimulus: "{{ruleset}}:fire", amount: 1, target: near.place });
            });
            command("daze", () => op({ op: "apply", creature: id("mira"), do: { op: "apply_condition", condition: "wk-camp:dazed" } }));
            command("unload", () => op({ op: "apply", creature: id("mira"),
              do: { op: "transfer_item", place: items_in(`character:${id("mira")}`).find((copy) => copy.id === "wk-camp:gate").place, to: "floor:2,0" } }));
            command("away", (words) => op({ op: "set_position", character: id(words[1]), position: null }));
            command("send", (words) => op({ op: "set_position", character: id(words[1]), position: { area: `wk-camp:${words[2]}`, at: [Number(words[3]), 0] } }));
            command("hours", (words) => op({ op: "advance_time", hours: Number(words[1]) }));
            command("go", () => op({ op: "run_event", event: "wk-camp:go" }));
            command("where", (words) => { const at = character(id(words[1])).position; say(at ? `${at.area} ${at.x}` : "null"); });
            command("holds", (words) => say(items_in(`character:${id(words[1])}`).map((copy) => copy.id).join(" ")));
            command("floor", () => say(items_in("floor:2,0").map((copy) => copy.id).join(" ")));
            command("state", (words) => say(character(id(words[1])).vitals.conditions.map((one) => one.split(":").pop()).join(" ")));
            command("here", () => say(characters({ area: "wk-camp:forge" }).map((one) => one.id).filter((one) => !one.endsWith("hero")).sort().join(" ")));
            command("households", () => say(["reed", "marsh"].map((word) => character(id(word)).data("home").household).join(" ")));
            """);
        scratch.Write("wk-camp/camp.json", $$"""
            [
              { "type": "item", "id": "gate", "name": "Sluice gate", "kind": "gear", "cost": 4, "currency": "{{ruleset}}:coin", "weight": 1 },
              { "type": "condition", "id": "dazed", "name": "Dazed", "after_ms": 3600000 },
              { "type": "character", "id": "porter", {{extends}}"name": "Porter", "vitals": { "tracks": { "{{track}}": {{health}} } } },
              { "type": "character", "id": "wolf", "name": "Wolf" },
              { "type": "character", "id": "hero", {{extends}}"name": "Hero"{{(own ? ", \"vitals\": { \"tracks\": { \"hp\": { \"current\": 10 } } }" : "")}} },
              { "type": "body", "id": "person", "name": "Person", "faction": "folk", "step_ms": 300 },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 300 },
              { "type": "event", "id": "go", "kind": "teleport", "area": "forge", "entry": "start" },
              {
                "type": "area", "id": "forge", "name": "Forge", "clock": { "mode": "real_time" },
                "map": ["+--+--+--+--+--+--+", "|                 |", "+--+--+--+--+--+--+"],
                "characters": [{ "id": "smith", {{extends}}"name": "Smith", "position": { "at": [5, 0] } }],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area", "id": "cellar", "name": "Cellar", "clock": { "mode": "real_time" },
                "map": ["+--+--+--+", "|        |", "+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "tactics", "id": "forge_tactics", "area": "forge", "people": { "body": "person" }, "bodies": [{ "id": "party", "body": "hero_body", "party": true }] },
              {
                "type": "campaign", "id": "camp", "name": "Works", "clock": { "mode": "real_time", "step_ms": 50 },
                "start": { "area": "{{start}}", "entry": "start" }, "party": { "min": 1, "max": 3 }, "inventory": { "shared": false }, "starting_party": ["hero"]
              }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(campaignPath, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
