using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>Who sees what happens somewhere, and who a conversation is with, by character ID (#12111).</summary>
public sealed class WitnessTests
{
    [Fact]
    public void EveryoneWhoCanSeeAPlaceIsAWitnessThePartysMembersToo()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        CampaignRunner runner = Start(set);

        // The guard is behind the wall, the drunk is down and the sleeper notices nothing. The clerk sees three cells.
        Assert.Equal("guide hero smith", Say(runner, "who 1 8 true"));
        Assert.Equal("guard guide hero smith", Say(runner, "who 1 8 false"));
        Assert.Equal("clerk guard", Say(runner, "who 4 2 true"));
        Assert.Equal("guide hero", Say(runner, "who 0 1 true"));

        // In another area, only who is there.
        Assert.Equal("cook", Say(runner, "cellar"));
        Say(runner, "send");
        Assert.Equal("cook guard", Say(runner, "cellar"));
        Assert.Equal("guide hero smith", Say(runner, "who 1 8 false"));
    }

    [Fact]
    public void AnActIsWitnessedByOthersThanThoseWhoDoIt()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        CampaignRunner runner = Start(set);

        // The party's own members don't catch the party, but do see what the smith does.
        FaultFact ours = Assert.Single(runner.Execute("our-theft", DeterministicRandom.Shared).OfType<FaultFact>());
        Assert.Equal((null, "wt-camp.town.smith"), (ours.By, string.Join(' ', ours.Witnesses)));
        FaultFact theirs = Assert.Single(runner.Execute("shove", DeterministicRandom.Shared).OfType<FaultFact>());
        Assert.Equal("wt-camp.town.smith", theirs.By);
        Assert.Equal(runner.State.Party.Select(member => member.Id).Order(StringComparer.Ordinal), theirs.Witnesses);

        // They are still the right people once one has left and the game is loaded.
        string guide = runner.State.Party[1].Id;
        Say(runner, "part");
        runner = Reload(set, runner);
        FaultRecord kept = ActorsDomain.StateOf(runner.State.Domains).Faults[^1];
        Assert.Equal("wt-camp.town.smith", kept.By);
        Assert.Contains(guide, kept.Witnesses);
        Assert.Equal("1 0", Say(runner, "saw"));
    }

    [Fact]
    public void AConversationSaysWhichCharacterItIsWithWhateverItsMemoryIsCalled()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        CampaignRunner runner = Start(set);
        runner.Execute("talk smith", DeterministicRandom.Shared);
        Assert.Equal("wt-camp.town.smith", InteractionDomain.Find(runner.State.Domains)!.ActiveCharacterId);
        runner = Reload(set, runner);
        AskWait ask = InteractionDomain.Find(runner.State.Domains)!;
        Assert.Equal(("wt-camp.town.smith", "guild"), (ask.ActiveCharacterId, ask.ActiveSpeakerId));
        runner.Execute("ask name", DeterministicRandom.Shared);
        runner.Execute("bye", DeterministicRandom.Shared);

        // A conversation that starts with nobody in particular isn't with the last one spoken to.
        Say(runner, "notice");
        Assert.Null(InteractionDomain.Find(runner.State.Domains)!.ActiveCharacterId);
    }

    private static string Say(CampaignRunner runner, string command) =>
        string.Join('\n', runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact is TextFact said ? said.Text : fact.Describe()));

    private static CampaignRunner Start(ModuleSet set)
    {
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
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

    private static ModuleSet Load(TempModules scratch)
    {
        scratch.Module("wt-art", "assets");
        scratch.Module("wt-rules", "ruleset");
        string campaignPath = scratch.Module("wt-camp", "campaign", requires: TempModules.Require("wt-rules", "^0.1.0") + ", " + TempModules.Require("wt-art", "^0.1.0"));
        scratch.Manifest("wt-camp", """
            { "format": 1, "id": "wt-camp", "kind": "campaign", "version": "0.1.0", "title": "Town",
              "requires": [{ "id": "wt-rules", "version": "^0.1.0" }, { "id": "wt-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/town.ts"] } }
            """);
        scratch.Write("wt-camp/scripts/out/town.js", """
            const names = (ids) => ids.map(id => character(id).name.toLowerCase()).sort().join(" ");
            command("who", (words) => say(names(world.witnesses({ x: Number(words[1]), y: 0 }, { radius: Number(words[2]), in_sight: words[3] === "true" }))));
            command("cellar", () => say(names(world.witnesses({ area: "wt-camp:cellar", x: 0, y: 0 }))));
            command("send", () => op({ op: "set_position", character: "wt-camp.town.guard", position: { area: "wt-camp:cellar", at: [2, 0] } }));
            command("our-theft", () => op({ op: "run_event", event: "wt-camp:theft" }));
            command("shove", () => op({ op: "run_event", event: "wt-camp:shove" }));
            command("part", () => op({ op: "run_event", event: "wt-camp:part" }));
            command("notice", () => op({ op: "run_event", event: "wt-camp:notice" }));
            command("saw", () => {
              const guide = characters().find(one => one.name === "Guide").id;
              say(`${expr(`memory('${guide}', 'brawls')`)} ${expr("memory('wt-camp.town.smith', 'brawls')")}`);
            });
            """);
        scratch.Write("wt-rules/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "10" }
            ]
            """);
        scratch.Write("wt-camp/camp.json", """
            [
              {
                "type": "area", "id": "town", "name": "Town",
                "map": ["+--+--+--+--+--+--+--+--+", "|        |              |", "+--+--+--+--+--+--+--+--+"],
                "characters": [
                  { "id": "smith", "name": "Smith", "position": { "at": [2, 0] }, "services": { "talk": "greet" } },
                  { "id": "guard", "name": "Guard", "position": { "at": [5, 0] } },
                  { "id": "sleeper", "name": "Sleeper", "position": { "at": [1, 0] }, "behavior": { "awareness_radius": 0 } },
                  { "id": "drunk", "name": "Drunk", "position": { "at": [1, 0] }, "vitals": { "tracks": { "hp": { "current": 0 } } } },
                  { "id": "clerk", "name": "Clerk", "position": { "at": [6, 0] }, "behavior": { "awareness_radius": 3 } }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area", "id": "cellar", "name": "Cellar",
                "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"],
                "characters": [{ "id": "cook", "name": "Cook", "position": { "at": [1, 0] } }],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "event", "id": "theft", "kind": "observe", "fault": "theft" },
              { "type": "event", "id": "shove", "kind": "observe", "fault": "custom", "by": "wt-camp.town.smith", "witness_state": "brawls" },
              { "type": "event", "id": "part", "kind": "dismiss", "character": "guide" },
              { "type": "event", "id": "greet", "kind": "ask", "speaker": "Smith", "speaker_id": "guild", "text": "Yes?", "topics": [{ "keywords": ["name"], "text": "Smith." }] },
              { "type": "event", "id": "notice", "kind": "ask", "speaker": "Notice board", "text": "Read what?", "topics": [{ "keywords": ["news"], "text": "None." }] },
              { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 10 } } } },
              { "type": "character", "id": "guide", "name": "Guide", "vitals": { "tracks": { "hp": { "current": 10 } } } },
              {
                "type": "campaign", "id": "camp", "name": "Town",
                "start": { "area": "town", "entry": "start" }, "party": { "min": 1, "max": 2 }, "starting_party": ["hero", "guide"]
              }
            ]
            """);
        return ModuleLoader.Load(campaignPath, [scratch.Root]);
    }
}
