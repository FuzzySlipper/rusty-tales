using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>Scripts hold characters by ID, attach their own data to them and create them (#12107).</summary>
public sealed class CharacterHandleTests
{
    private const string CharacterData = """
        "character_data": {
          "person": {
            "type": { "record": { "household": "string", "errands": "number", "note": "string?" } },
            "default": { "household": "", "errands": 0, "note": null }
          },
          "ledger": { "type": { "map": { "record": { "ranks": "number" } } }, "default": {} }
        }
        """;

    [Fact]
    public void TypeScriptReadsCharactersAndCreatesThemWithTheDeclaredTypes()
    {
        using TempModules scratch = new();
        string camp = Write(scratch, """
            command("settle", () => {
              const porter: string = character_id("hc-rules:porter", "reed_house");
              const known: boolean = character_exists(porter);
              if (known) return "already here";
              op({ op: "create_character", definition: "hc-rules:porter", key: "reed_house", data: { person: { household: "reed", errands: 2 } }, behaviors: [{ id: "hc-camp:grows", config: { every_ms: 1000 } }] });
              return undefined;
            });
            command("list-people", () => {
              for (const person of characters({ data: "person", with: ["vitals"] })) {
                const data = person.data("person");
                if (!data) continue;
                const errands: number = data.errands;
                const health: number | undefined = person.vitals.tracks["hp"]?.current;
                const place: CharacterPosition | null = person.position;
                say(`${person.id} ${person.definition} ${data.household} ${errands} ${data.note} ${health} ${place === null} ${person.party === null} ${person.has("progression")}`);
                set_character_data(person.id, "person", { ...data, errands: errands + 1 });
              }
              const crew: PartyHandle = party();
              const first: CharacterHandle | undefined = crew.members[0];
              say(`${first?.position?.x} ${first?.belongings.balances["gold"]} ${first?.stats.attributes["wit"]} ${first?.combat.busy}`);
            });
            behavior("grows", {
              start: (self) => {
                const id: string = self.owner.character;
                say(`${character(id).name} starts`);
                self.after(self.config.every_ms, "tick");
              },
              timers: { tick: (self) => { self.set("ticks", self.state.ticks + 1); say(`${self.owner.name} ticks`); } },
            });
            """);
        (int code, string output) = CampaignTests.Run(scratch, "module", "validate", camp, "--modules", scratch.Root);
        Assert.True(code == 0, output);
        (_, CampaignRunner runner) = Start(camp, scratch);
        Assert.Contains("Mira starts", Said(runner, "settle"));
        Assert.Equal(["hc-camp.porter.reed_house hc-rules:porter reed 2 null 7 true true false", "0 5 18 false"], Said(runner, "list-people"));
        Assert.Contains(Said(runner, "list-people"), line => line.Contains(" reed 3 ", StringComparison.Ordinal));

        // Mistyped names and values are compile errors.
        scratch.Write("hc-camp/scripts/main.ts", """
            behavior("grows", { timers: { tick: (self) => { self.owner.object; } } });
            command("bad", () => {
              character("x").data("nobody");
              character("x").has("wings");
              set_character_data("x", "person", { household: 4, errands: 0 });
              character_id("hc-rules:nobody", "a");
              characters({ near: 4 });
              party()[0];
            });
            """);
        (code, output) = CampaignTests.Run(scratch, "module", "validate", camp, "--modules", scratch.Root);
        Assert.NotEqual(0, code);
        foreach (int line in new[] { 1, 3, 4, 5, 6, 7, 8 })
        {
            Assert.Contains($"scripts/main.ts({line},", output, StringComparison.Ordinal);
        }
    }

    // The spec's case 7, without the forge visit: people off the map, one of them sent away.
    [Theory]
    [InlineData("wolf first")]
    [InlineData("wolf last")]
    public void TwoPortersKeepTheirIdsHealthAndHouseholdsWhoeverElseIsCreated(string order)
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """
            const wolf = () => op({ op: "create_character", definition: "hc-rules:wolf", key: "grey" });
            const porter = (house) => op({ op: "create_character", definition: "hc-rules:porter", key: house + "_house", data: { person: { household: house, errands: 0 } } });
            command("wolf", () => wolf());
            command("porters", () => { porter("reed"); porter("marsh"); });
            command("ids", () => say(character_id("hc-rules:porter", "reed_house") + " " + character_id("hc-rules:porter", "marsh_house")));
            command("send-away", () => set_character_data("hc-camp.porter.marsh_house", "person", { household: "marsh", errands: 0, note: "away" }));
            command("people", () => { for (const p of characters({ data: "person" })) say(`${p.id} ${p.data("person").household} ${p.data("person").note} ${p.vitals.tracks.hp.current} ${p.position}`); });
            command("everyone", () => say(characters().map(c => c.id).join(" ")));
            """);
        (ModuleSet set, CampaignRunner runner) = Start(camp, scratch);
        string[] ids = ["hc-camp.porter.reed_house hc-camp.porter.marsh_house"];
        Assert.Equal(ids, Said(runner, "ids"));
        Assert.Empty(Said(runner, "people"));
        foreach (string command in order == "wolf first" ? new[] { "wolf", "porters" } : ["porters", "wolf"])
        {
            Assert.DoesNotContain(Run(runner, command), fact => fact is ScriptRefusedFact or ScriptFailedFact);
        }

        Said(runner, "send-away");
        for (int pass = 0; pass < 2; pass++)
        {
            Assert.Equal(ids, Said(runner, "ids"));
            Assert.Equal(["hc-camp.porter.marsh_house marsh away 7 null", "hc-camp.porter.reed_house reed null 7 null"], Said(runner, "people"));
            Assert.Equal(["hc-camp.ann hc-camp.bo hc-camp.porter.marsh_house hc-camp.porter.reed_house hc-camp.wolf.grey"], Said(runner, "everyone"));
            Assert.Contains(Run(runner, "porters"), fact => fact is ScriptRefusedFact refused && refused.Reason.Contains("already used in this campaign", StringComparison.Ordinal));
            runner = Reload(set, runner);
        }
    }

    [Fact]
    public void ReadingAndListingAttachNothingAndTheDefaultIsAttachedOnlyWhenAsked()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """
            command("peek", () => {
              say(`${character("hc-camp.ann").data("person") === null} ${characters({ data: "person" }).map(c => c.id).join(",")}`);
            });
            command("attach", () => { set_character_data("hc-camp.bo", "person"); say(`${character("hc-camp.bo").data("person") === null}`); });
            command("recall", () => say(JSON.stringify(character("hc-camp.bo").data("person"))));
            command("detach", () => remove_character_data("hc-camp.bo", "person"));
            """);
        (ModuleSet set, CampaignRunner runner) = Start(camp, scratch);
        Assert.Equal(["true "], Said(runner, "peek"));
        Assert.DoesNotContain("character_data", SaveFile.ToJson(runner.State, set), StringComparison.Ordinal);

        // The handler that attaches it still sees the state from before.
        Assert.Equal(["true"], Said(runner, "attach"));
        for (int pass = 0; pass < 2; pass++)
        {
            Assert.Equal(["true hc-camp.bo"], Said(runner, "peek"));
            Assert.Equal(["""{"household":"","errands":0,"note":null}"""], Said(runner, "recall"));
            runner = Reload(set, runner);
        }

        Assert.Contains(Run(runner, "detach"), fact => fact is ScriptCharacterDataFact { Character: "hc-camp.bo", Value: null });
        Assert.Equal(["true "], Said(runner, "peek"));
    }

    [Fact]
    public void AModuleSeesOnlyItsOwnCharacterData()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(
            scratch,
            """
            command("both", () => { set_character_data("hc-camp.ann", "person", { household: "camp", errands: 1 }); action("hc-rules:mark", { id: "hc-camp.ann" }); });
            command("mine", () => say(character("hc-camp.ann").data("person").household + " " + query("hc-rules:house", { id: "hc-camp.ann" })));
            command("theirs", () => say(character("hc-camp.ann").data("secret")));
            """,
            """
            exportAction("mark", (args) => set_character_data(args.id, "person", "ruleset"));
            exportQuery("house", (args) => character(args.id).data("person"));
            """);
        (ModuleSet set, CampaignRunner runner) = Start(camp, scratch);
        Run(runner, "both");
        Assert.Equal(["camp ruleset"], Said(runner, "mine"));
        Assert.Equal(["camp ruleset"], Said(Reload(set, runner), "mine"));
        Assert.Contains("""declares no character data "secret"; it declares person, ledger""", Failure(runner, "theirs"), StringComparison.Ordinal);
    }

    [Fact]
    public void ARemovedCharacterTakesItsDataAndBehaviorsAlongAndReadingItSaysSo()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """
            const ID = "hc-camp.porter.reed_house";
            command("make", () => op({ op: "create_character", definition: "hc-rules:porter", key: "reed_house", data: { person: { household: "reed", errands: 0 } }, behaviors: [{ id: "hc-camp:grows", config: { every_ms: 1000 } }] }));
            command("erase", () => op({ op: "manage_roster", action: "delete", member: ID }));
            command("recall", () => say(character(ID).name));
            command("exists", () => say(`${character_exists(ID)} ${characters({ data: "person" }).length}`));
            command("late", () => set_character_data(ID, "person"));
            command("wait-a-bit", () => op({ op: "advance_time", minutes: 1, reason: "wait" }));
            behavior("grows", {
              start: (self) => self.after(self.config.every_ms, "tick"),
              timers: { tick: (self) => { self.set("ticks", self.state.ticks + 1); say(`${self.owner.character} ticked`); } },
            });
            """);
        (ModuleSet set, CampaignRunner runner) = Start(camp, scratch);
        Run(runner, "make");
        CampaignRunner other = Reload(set, runner);
        Assert.Contains("hc-camp.porter.reed_house ticked", Said(other, "wait-a-bit"));
        Assert.Equal(["true 1"], Said(other, "exists"));

        Assert.Contains(Run(runner, "erase"), fact => fact is BehaviorOwnerFact);
        Assert.Equal(["false 0"], Said(runner, "exists"));
        Assert.Empty(Said(runner, "wait-a-bit"));
        Assert.Contains("no character has the ID 'hc-camp.porter.reed_house'", Failure(runner, "recall"), StringComparison.Ordinal);
        Assert.Contains("character_exists(id) checks first", Failure(runner, "recall"), StringComparison.Ordinal);
        Assert.Contains(Run(runner, "late"), fact => fact is ScriptRefusedFact);
        using JsonDocument save = JsonDocument.Parse(SaveFile.ToJson(runner.State, set));
        Assert.DoesNotContain("@attached", save.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("household", save.RootElement.GetRawText(), StringComparison.Ordinal);

        // An ID is never used again.
        Assert.Contains(Run(runner, "make"), fact => fact is ScriptRefusedFact refused && refused.Reason.Contains("never used again", StringComparison.Ordinal));
    }

    [Fact]
    public void NobodyIsCreatedWhenTheirDataOrBehaviorIsWrong()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """
            const make = (more) => op({ op: "create_character", definition: "hc-rules:porter", key: "reed", ...more });
            command("bad-data", () => make({ data: { person: { household: 4, errands: 0 } } }));
            command("no-data", () => make({ data: { nobody: 1 } }));
            command("bad-config", () => make({ behaviors: [{ id: "hc-camp:grows", config: { every_ms: "soon" } }] }));
            command("bad-key", () => op({ op: "create_character", definition: "hc-rules:porter", key: "Reed House" }));
            command("bad-id-key", () => say(character_id("hc-rules:porter", "17")));
            command("count", () => say(`${characters().length}`));
            behavior("grows", { start: () => {}, timers: { tick: () => {} } });
            """);
        (_, CampaignRunner runner) = Start(camp, scratch);
        foreach ((string command, string reason) in new[]
        {
            ("bad-data", "data.person.household"), ("no-data", "declares no character data 'nobody'"), ("bad-config", "every_ms"),
            ("bad-key", "can't be part of a character ID"), ("bad-id-key", "can't be part of a character ID"),
        })
        {
            Assert.Contains(Run(runner, command), fact => fact.Describe().Contains(reason, StringComparison.Ordinal));
            Assert.Equal(["2"], Said(runner, "count"));
        }
    }

    [Fact]
    public void AHandleIsTheSameObjectWithinACallAndFrozen()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """
            command("same", () => {
              const ann = character("hc-camp.ann");
              say(`${ann === party().members[0]} ${characters().includes(ann)} ${JSON.stringify(ann)} ${Object.isFrozen(ann)}`);
            });
            command("write", () => { "use strict"; character("hc-camp.ann").name = "Someone"; });
            command("filter", () => characters({ nearby: true }));
            command("capability", () => character("hc-camp.ann").has("wings"));
            command("area", () => say(`${characters({ area: "room" }).map(c => c.name).join(",")}`));
            command("no-area", () => characters({ area: "nowhere" }));
            command("no-party", () => party("nobody"));
            """);
        (_, CampaignRunner runner) = Start(camp, scratch);
        Assert.Equal(["""true true {"id":"hc-camp.ann"} true"""], Said(runner, "same"));
        Failure(runner, "write");
        Assert.Contains("its options are area, with, data", Failure(runner, "filter"), StringComparison.Ordinal);
        Assert.Contains("vitals", Failure(runner, "capability"), StringComparison.Ordinal);
        Assert.Equal(["Sentry,Sentry"], Said(runner, "area"));
        Assert.Contains("nowhere", Failure(runner, "no-area"), StringComparison.Ordinal);
        Assert.Contains("no party has that ID", Failure(runner, "no-party"), StringComparison.Ordinal);
    }

    // As in tales-rifles: an order for one of two soldiers with the same name.
    [Fact]
    public void AnOrderReachesTheRightOneOfTwoSoldiersWithOneName()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """
            command("order", (words) => {
              const soldier = party().members.find(member => member.id === words[1]);
              op({ op: "apply", creature: soldier.id, do: { op: "damage", track: "hc-rules:hp", amount: "3" } });
            });
            command("health", () => say(party().members.map(m => `${m.name}:${m.vitals.tracks.hp.current}`).join(" ")));
            """);
        (_, CampaignRunner runner) = Start(camp, scratch);
        Run(runner, "order hc-camp.bo");
        Assert.Equal(["Sentry:10 Sentry:7"], Said(runner, "health"));
    }

    // As in tales-wizardry: practice kept for each character, whatever the party order.
    [Fact]
    public void ASkillRecordFollowsItsCharacterThroughReorderRosterAndReload()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """
            command("practise", () => set_character_data("hc-camp.bo", "ledger", { ...(character("hc-camp.bo").data("ledger") ?? {}), locks: { ranks: 3 } }));
            command("ranks", () => say(party().members.map(m => m.data("ledger")?.locks?.ranks ?? 0).join(" ")));
            command("bench", () => op({ op: "manage_roster", action: "deactivate", member: "hc-camp.bo" }));
            command("return", () => op({ op: "manage_roster", action: "activate", member: "hc-camp.bo" }));
            command("benched", () => say(`${character("hc-camp.bo").data("ledger").locks.ranks} ${character("hc-camp.bo").party}`));
            """);
        (ModuleSet set, CampaignRunner runner) = Start(camp, scratch);
        Run(runner, "practise");
        Assert.Equal(["0 3"], Said(runner, "ranks"));
        Character first = runner.State.Party[0];
        runner.State.Party.RemoveAt(0);
        runner.State.Party.Add(first);
        Assert.Equal(["3 0"], Said(runner, "ranks"));
        Run(runner, "bench");
        runner = Reload(set, runner);
        Assert.Equal(["3 null"], Said(runner, "benched"));
        Run(runner, "return");
        Assert.Equal(["0 3"], Said(runner, "ranks"));
    }

    [Fact]
    public void HotbarAndSkillOperationsFollowTheIdAndRefuseAPartyNumber()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """
            command("grant", () => {
              op({ op: "grant_skill_points", member: "hc-camp.bo", amount: 3 });
              op({ op: "hotbar_bind", slot: 1, kind: "command", id: "peek", member: "hc-camp.bo" });
            });
            command("number", () => op({ op: "grant_skill_points", member: "2", amount: 3 }));
            command("integer", () => op({ op: "hotbar_clear", slot: 1, member: 2 }));
            """);
        (_, CampaignRunner runner) = Start(camp, scratch);
        Character first = runner.State.Party[0];
        runner.State.Party.RemoveAt(0);
        runner.State.Party.Add(first);
        Run(runner, "grant");
        Assert.Equal([3, 0], runner.State.Party.Select(member => (int)member.SkillPoints));
        Assert.Equal(["hc-camp.bo"], HotbarDomain.StateOf(runner.State.Domains).Members.Keys);
        Assert.Contains(Run(runner, "number"), fact => fact is ScriptRefusedFact refused && refused.Reason.Contains("Scripts name characters by ID", StringComparison.Ordinal));
        Assert.Contains(Run(runner, "integer"), fact => fact is ScriptRefusedFact or ScriptFailedFact);
        Assert.Equal([3, 0], runner.State.Party.Select(member => (int)member.SkillPoints));
    }

    [Fact]
    public void ReadsDuringAFightShowTheFightsHealth()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """
            project("health", {}, () => party().members.map(m => ({ hp: m.vitals.tracks.hp.current, down: m.vitals.down })));
            """);
        (ModuleSet set, CampaignRunner runner) = Start(camp, scratch);
        runner.RunEvent(set.Rules!.Find(DefinitionTypes.Event, "hc-camp:fight", out _)!, DeterministicRandom.Shared);
        CombatDecision decision = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
        Assert.Equal(TestFighters.At(runner, 1, 1), decision.ActorId);
        Assert.Equal("""[{"down":false,"hp":10},{"down":false,"hp":10}]""", View(runner));
        string action = decision.Actions.First(entry => entry.Name == "Wound").Id;
        CampaignCombatCommandResult result = runner.Fights.SubmitCombat(new CombatCommand.UseAction(decision.ActorId, action, [decision.ActorId]), DeterministicRandom.Shared);
        Assert.True(result.Accepted, result.Reason);
        Assert.NotNull(runner.State.PendingCombat);
        Assert.Equal("""[{"down":false,"hp":6},{"down":false,"hp":10}]""", View(runner));

        static string View(CampaignRunner runner) => runner.Rules.Scripts!.ProjectView(new CampaignContext(runner, null, []), "hc-camp", "health")!.Value.GetRawText();
    }

    [Fact]
    public void ASaveWhoseDataNoLongerFitsItsDeclarationStillLoads()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """
            command("mark", () => { set_character_data("hc-camp.ann", "person", { household: "reed", errands: 1 }); set_character_data("hc-camp.ann", "ledger"); });
            """);
        (ModuleSet set, CampaignRunner runner) = Start(camp, scratch);
        Run(runner, "mark");
        string save = SaveFile.ToJson(runner.State, set)
            .Replace("\"household\": \"reed\"", "\"household\": 4", StringComparison.Ordinal)
            .Replace("\"household\":\"reed\"", "\"household\":4", StringComparison.Ordinal)
            .Replace("\"ledger\"", "\"forgotten\"", StringComparison.Ordinal);
        List<ModuleDiagnostic> problems = [];
        List<ModuleDiagnostic> warnings = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(save), "game.json", set, problems, warnings: warnings);
        Assert.Empty(problems);
        Assert.NotNull(state);
        ModuleScriptState module = state.Domains.Get(ScriptsSection.Instance).Of("hc-camp");
        Assert.Equal("", module.CharacterData("person", "hc-camp.ann")!.Value.GetProperty("household").GetString());
        Assert.Null(module.CharacterData("forgotten", "hc-camp.ann"));
        Assert.Contains(warnings, problem => problem.Message.Contains("no longer declares character data 'forgotten'", StringComparison.Ordinal));
        Assert.Contains(warnings, problem => problem.Message.Contains("Resetting it to its declared default", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "Person": { "type": "string", "default": "" } }""", "$.scripts.character_data.Person")]
    [InlineData("""{ "person": { "type": "number", "default": "none" } }""", "$.scripts.character_data.person")]
    [InlineData("""["person"]""", "$.scripts.character_data")]
    public void AWrongDeclarationIsRefusedWhereItIs(string declaration, string path)
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, "", characterData: $"\"character_data\": {declaration}");
        ModuleSet set = ModuleLoader.Load(camp, [scratch.Root]);
        Assert.Contains(set.Diagnostics, problem => problem.JsonPath?.StartsWith(path, StringComparison.Ordinal) == true);
    }

    [Fact]
    public void AStartHandlerNeedsABehaviorThatCharactersCanHave()
    {
        using TempModules scratch = new();
        string camp = WriteCompiled(scratch, """behavior("grows", { start: () => {} });""", owners: "board_object");
        ModuleSet set = ModuleLoader.Load(camp, [scratch.Root]);
        Assert.Contains(set.Diagnostics, problem => problem.Rule == "script.behavior-start");
    }

    [Fact]
    public void SchemaDescribesEveryCallWithAnExample()
    {
        using TempModules scratch = new();
        using StringWriter text = new();
        Assert.Equal(0, TalesCli.Run(["schema", "scripts"], text, scratch.Root));
        foreach (string call in CharacterHandlesNames)
        {
            Assert.Contains($"  {call}", text.ToString(), StringComparison.Ordinal);
            Assert.Contains(ScriptDeclarations.CharacterCalls, entry => entry.Signature.StartsWith(call, StringComparison.Ordinal) && entry.Example.Contains(call.TrimEnd('<'), StringComparison.Ordinal));
        }

        Assert.Contains("character_data (optional)", text.ToString(), StringComparison.Ordinal);

        // The same examples, and those of a handle's own methods and of creating someone, in the JSON and in tales.d.ts.
        using StringWriter json = new();
        Assert.Equal(0, TalesCli.Run(["schema", "scripts", "--json"], json, scratch.Root));
        using JsonDocument schema = JsonDocument.Parse(json.ToString());
        JsonElement described = schema.RootElement.GetProperty("characters");
        List<string> examples = [.. described.GetProperty("calls").EnumerateArray().Concat(described.GetProperty("methods").EnumerateArray()).Select(entry => entry.GetProperty("example").GetString()!)];
        Assert.Equal(CharacterHandlesNames.Length + 2, examples.Count);
        string declarations = File.ReadAllText(Path.Combine(Rules.RepositoryRoot, "tests/RustyTales.Tests/Golden/tales-script-surface.d.ts"));
        foreach (string use in new[] { ".has(\"", ".data(\"", "op({ op: \"create_character\"" })
        {
            string example = Assert.Single(examples, entry => entry.Contains(use, StringComparison.Ordinal));
            Assert.Contains($"    example: {example}", text.ToString(), StringComparison.Ordinal);
            Assert.Contains($"Example: `{example}`", declarations, StringComparison.Ordinal);
        }
    }

    private static readonly string[] CharacterHandlesNames =
        ["character(", "character_exists(", "characters(", "party(", "party_exists(", "parties(", "party_id(", "character_id(", "set_character_data<", "remove_character_data("];

    private static List<PlayFact> Run(CampaignRunner runner, string line) => runner.Execute(line, DeterministicRandom.Shared);

    private static List<string> Said(CampaignRunner runner, string line)
    {
        List<PlayFact> facts = Run(runner, line);
        Assert.True(!facts.Any(fact => fact is ScriptFailedFact), string.Join("\n", facts.Select(fact => fact.Describe())));
        return facts.OfType<ScriptSaidFact>().Select(fact => fact.Text).ToList();
    }

    private static string Failure(CampaignRunner runner, string line) => Assert.Single(Run(runner, line).OfType<ScriptFailedFact>()).Reason;

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.True(state is not null && problems.Count == 0, string.Join("\n", problems));
        return new CampaignRunner(set.Rules!, state!) { DefaultCombatControl = CombatControlMode.Manual };
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(string camp, TempModules scratch)
    {
        ModuleSet set = ModuleLoader.Load(camp, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3))
        {
            DefaultCombatControl = CombatControlMode.Manual,
        };
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }

    private static string WriteCompiled(TempModules scratch, string campaignJs, string rulesJs = "", string characterData = CharacterData, string owners = "character")
    {
        string camp = Write(scratch, "", characterData, owners);
        scratch.Write("hc-camp/scripts/out/main.js", campaignJs.Contains("behavior(", StringComparison.Ordinal) ? campaignJs : campaignJs + "\nbehavior(\"grows\", {});");
        scratch.Write("hc-rules/scripts/out/rules.js", rulesJs.Length > 0 ? rulesJs : "exportAction(\"mark\", () => {}); exportQuery(\"house\", () => \"\");");
        return camp;
    }

    private static string Write(TempModules scratch, string campaignTs, string characterData = CharacterData, string owners = "character")
    {
        scratch.Module("hc-art", "assets");
        scratch.Module("hc-rules", "ruleset");
        scratch.Manifest("hc-rules", """
            { "format": 1, "id": "hc-rules", "kind": "ruleset", "version": "0.1.0", "title": "Handles", "provenance": "Test.", "requires": [],
              "scripts": { "files": ["scripts/rules.ts"], "character_data": { "person": { "type": "string", "default": "" } },
                "exports": { "actions": { "mark": { "params": { "id": "string" } } }, "queries": { "house": { "params": { "id": "string" }, "returns": "string" } } } } }
            """);
        scratch.Write("hc-rules/scripts/rules.ts", """
            exportAction("mark", (args) => set_character_data(args.id, "person", "ruleset"));
            exportQuery("house", (args) => character(args.id).data("person") ?? "");
            """);
        scratch.Write("hc-rules/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "class", "id": "hero", "name": "Hero", "levels": [{ "xp": 0, "hp": "10" }], "actions": [{ "action": "wound" }] },
              { "type": "character-creation", "id": "start", "name": "Start", "default": true, "attributes": ["wit"], "attribute_roll": "10" },
              { "type": "action", "id": "wound", "name": "Wound", "cost": { "action": 1 }, "target": "self", "always": [{ "op": "damage", "track": "hp", "amount": "4" }] },
              { "type": "character", "id": "rat", "name": "Rat", "vitals": { "tracks": { "hp": "10" } }, "stats": { "wit": 5 }, "combat": { "actions": [{ "action": "wound" }] } },
              { "type": "character", "id": "porter", "name": "Mira", "vitals": { "tracks": { "hp": { "current": 7, "max": 8 } } }, "stats": { "wit": 9 } },
              { "type": "character", "id": "wolf", "name": "Grey", "vitals": { "tracks": { "hp": { "current": 5, "max": 5 } } }, "stats": { "wit": 3 } },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 6, "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              }
            ]
            """);
        string camp = scratch.Manifest("hc-camp", $$"""
            { "format": 1, "id": "hc-camp", "kind": "campaign", "version": "0.1.0", "title": "Handles", "provenance": "Test.",
              "requires": [{{TempModules.Require("hc-rules", "*")}}, {{TempModules.Require("hc-art", "*")}}],
              "scripts": { "files": ["scripts/main.ts"], {{characterData}},
                "behaviors": { "grows": { "owners": ["{{owners}}"], "config": { "every_ms": "number" }, "state": { "ticks": 0 } } } } }
            """);
        scratch.Write("hc-camp/scripts/main.ts", campaignTs);
        static string Soldier(string id, int wit) => $$"""
            { "type": "character", "id": "{{id}}", "name": "Sentry",
              "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
              "stats": { "wit": {{wit}} },
              "progression": { "creation": "hc-rules:start", "levels": [{ "class": "hc-rules:hero", "gain": 10 }] },
              "belongings": { "balances": { "gold": 5 } } }
            """;
        scratch.Write("hc-camp/camp.json", $$"""
            [
              {{Soldier("ann", 18)}}, {{Soldier("bo", 16)}},
              { "type": "campaign", "id": "camp", "name": "Handles", "start": { "area": "room", "entry": "in" }, "party": { "min": 1, "max": 3 }, "starting_party": ["ann", "bo"] },
              { "type": "encounter", "id": "rats", "name": "Rats", "members": [{ "character": "hc-rules:rat", "count": 1 }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "rats", "combat": "hc-rules:fight" },
              { "type": "area", "id": "room", "name": "Room", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            ]
            """);
        return camp;
    }
}
