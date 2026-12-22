using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class QuickSpellTests
{
    [Fact]
    public void QuickSpell_AssignCastClearSaveLoad_AndProject()
    {
        using TempModules scratch = new();
        string campDir = WriteQuickSpellFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 31);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Assign known spell to member 1.
        var setFacts = runner.Execute("quickspell set 1 rules:mend", DeterministicRandom.Shared);
        Assert.DoesNotContain(setFacts, f => f is RefusedFact);
        Assert.Equal("rules:mend", HotbarDomain.StateOf(state.Domains).QuickSpells[state.Party[0].Id]);

        // Unlearned spell refuses cleanly.
        var unlearnedFacts = runner.Execute("quickspell set 1 rules:spark", DeterministicRandom.Shared);
        Assert.Contains(unlearnedFacts, f => f is RefusedFact && f.Describe().Contains("does not know"));

        // Cast quick spell invokes the assigned spell.
        var castFacts = runner.Execute("quickspell cast 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(castFacts, f => f is RefusedFact);

        // Save/load preserves quick spell assignment.
        string saved = SaveFile.ToJson(state, set);
        List<RustyTales.Kernel.Modules.ModuleDiagnostic> problems = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "qs.save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal("rules:mend", HotbarDomain.StateOf(loaded.Domains).QuickSpells[loaded.Party[0].Id]);

        // Clear quick spell removes it cleanly.
        var clearFacts = runner.Execute("quickspell clear 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(clearFacts, f => f is RefusedFact);
        Assert.False(HotbarDomain.StateOf(state.Domains).QuickSpells.ContainsKey(state.Party[0].Id));

        // Casting with no quick spell assigned gives actionable guidance.
        var emptyCast = runner.Execute("quickspell cast 1", DeterministicRandom.Shared);
        Assert.Contains(emptyCast, f => f is RefusedFact && f.Describe().Contains("no quick spell assigned"));
    }

    [Fact]
    public void SessionProjection_ExposesQuickSpellOnMemberAndHotbar()
    {
        using TempModules scratch = new();
        WriteQuickSpellFixture(scratch);
        List<string> packs = new[] { "rules", "qs-art", "qs-camp" }
            .Select(dir => EngineContentTests.Pack(Path.Combine(scratch.Root, dir), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;

            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "32" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            using (JsonDocument assign = JsonDocument.Parse("""{"action":"play","command":"quickspell set 1 rules:mend"}"""))
            {
                GameCommands.Run(session, engine, assign.RootElement);
            }

            JsonObject proj = SessionProjection.Build(session);
            JsonArray party = Assert.IsType<JsonArray>(proj["party"]);
            JsonObject m1 = Assert.IsType<JsonObject>(party[0]);
            Assert.Equal("rules:mend", (string?)m1["quickSpellId"]);
            Assert.Equal("Mend", (string?)m1["quickSpellName"]);

            JsonObject hotbar = Assert.IsType<JsonObject>(proj["slices"]!["hotbar"]);
            JsonArray members = Assert.IsType<JsonArray>(hotbar["members"]);
            JsonObject hm1 = Assert.IsType<JsonObject>(members[0]);
            JsonObject qs = Assert.IsType<JsonObject>(hm1["quick_spell"]);
            Assert.Equal("rules:mend", (string?)qs["id"]);
            Assert.Equal("Mend", (string?)qs["name"]);
        });
    }

    private static string WriteQuickSpellFixture(TempModules scratch)
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write("rules/spells.json", """
            [
              {
                "type": "spell",
                "id": "mend",
                "name": "Mend",
                "school": "body",
                "tier": 1,
                "lists": { "warrior": 1 },
                "range": "Self",
                "duration": "Instant",
                "area": "Self",
                "casting_time": "1 action",
                "description": "Restores 2 hit points.",
                "field": {
                  "target": "self",
                  "operations": [
                    { "op": "heal", "track": "hit_points", "amount": "2" }
                  ]
                }
              },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "school": "air",
                "tier": 1,
                "lists": { "warrior": 1 },
                "range": "Short",
                "duration": "Instant",
                "area": "1 target",
                "casting_time": "1 action",
                "description": "Sends sparks flying.",
                "field": {
                  "target": "none",
                  "text": "Sparks fly."
                }
              }
            ]
            """);

        scratch.Module("qs-art", "assets");
        string camp = scratch.Module("qs-camp", "campaign");
        scratch.Write("qs-camp/module.json", """
            {
              "format": 1,
              "id": "qs-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "QuickSpell Test",
              "requires": [
                { "id": "rules", "version": ">=0.1.0" },
                { "id": "qs-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);

        scratch.Write("qs-camp/world.json", """
            [
              {
                "type": "npc",
                "id": "mage",
                "character": {
                  "name": "Serena",
                  "creation": "rules:c",
                  "levels": [{ "class": "rules:warrior", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hit_points": { "current": 8, "max": 10 } },
                  "balances": { "gold": 25 },
                  "equipment": [],
                  "spells": ["rules:mend"],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "QuickSpell Campaign",
                "start": { "area": "qs-camp:hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["mage"],
                "spellbook": {
                  "quick_spell": {}
                }
              }
            ]
            """);
        return camp;
    }
}
