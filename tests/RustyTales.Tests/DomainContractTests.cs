using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;
using RustyTales.Tests.Beacons;

namespace RustyTales.Tests;

/// <summary>
/// The domain contracts, proved with <see cref="BeaconDomain"/>, a domain that
/// references only RustyTales.Sdk: its definition type is read, checked and
/// described by the CLI, its command runs in a campaign, its facts and
/// projection report, its state section saves and loads, and its generator
/// step runs.
/// </summary>
public sealed class DomainContractTests
{
    internal static readonly DomainRegistry Domains = TalesDomains.Build([new BeaconDomain()]);

    internal static string WriteBeacons(TempModules modules, string beacons, string? clock = null)
    {
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        string campaign = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        string clockField = clock is null ? "" : $", \"clock\": {clock}";
        modules.Write("tale/campaign.json", $$"""{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 }, "starting_party": ["keeper"]{{clockField}} }""");
        modules.Write("tale/keeper.json", """
            { "type": "character", "id": "keeper", "name": "Keeper",
              "vitals": { "tracks": { "hit_points": { "current": 8, "max": 8 } } },
              "stats": { "str": 10 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 8 }], "experience": 0 } }
            """);
        modules.Write("tale/beacons.json", beacons);
        return campaign;
    }

    private const string ThreeBeacons = """
        [
          { "type": "beacon", "id": "hill", "name": "Hill", "links": ["tower"] },
          { "type": "beacon", "id": "tower", "name": "Tower", "links": ["hill"] },
          { "type": "beacon", "id": "coast", "name": "Coast" }
        ]
        """;

    private static (ModuleSet Set, CampaignRunner Runner) Start(string campaign)
    {
        ModuleSet set = ModuleLoader.Load(campaign, [], domains: Domains);
        Assert.True(set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition tale = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, tale, CampaignRunner.StartingParty(rules, tale)!, seed: 3);
        return (set, new CampaignRunner(rules, state));
    }

    private static (int Code, string Output) Tales(TempModules modules, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, modules.Root, Domains);
        return (code, output.ToString());
    }

    [Fact]
    public void TheCliDescribesARegisteredDomain()
    {
        using TempModules modules = new();

        (int code, string beacon) = Tales(modules, "schema", "beacon");
        Assert.Equal(0, code);
        Assert.Contains("A signal beacon.", beacon, StringComparison.Ordinal);
        Assert.Contains("links", beacon, StringComparison.Ordinal);

        (_, string domains) = Tales(modules, "schema", "domains");
        Assert.Contains("beacons", domains, StringComparison.Ordinal);
        Assert.Contains("light <beacon>", domains, StringComparison.Ordinal);
        Assert.Contains("beacon_lit", domains, StringComparison.Ordinal);
        Assert.Contains("vault", domains, StringComparison.Ordinal);

        (_, string renderers) = Tales(modules, "schema", "renderers");
        Assert.Contains("beacon_flame", renderers, StringComparison.Ordinal);
        Assert.Contains("rigged_glb", renderers, StringComparison.Ordinal);

        (_, string steps) = Tales(modules, "schema", "gen-steps");
        Assert.Contains("beacon_ring", steps, StringComparison.Ordinal);
        Assert.Contains("cellular", steps, StringComparison.Ordinal);

        // Without the domain, the type isn't there.
        using StringWriter plain = new();
        Assert.NotEqual(0, TalesCli.Run(["schema", "beacon"], plain, modules.Root));
    }

    [Fact]
    public void ModuleValidationRunsTheDomainsFieldReadAndSetChecks()
    {
        using TempModules modules = new();
        string campaign = WriteBeacons(modules, """
            [
              { "type": "beacon", "id": "hill", "name": "Hill", "links": ["hill"] },
              { "type": "beacon", "id": "coast", "name": "Coast", "height": 3 }
            ]
            """);

        // The type's fields, then its reader hook, when the definition reads.
        (int code, string output) = Tales(modules, "module", "validate", campaign);
        Assert.NotEqual(0, code);
        Assert.True(output.Contains("beacon.self_link", StringComparison.Ordinal), output);
        Assert.Contains("A beacon can't link to itself.", output, StringComparison.Ordinal);
        Assert.Contains("height", output, StringComparison.Ordinal);

        // References to the type resolve like any other.
        modules.Write("tale/beacons.json", """[{ "type": "beacon", "id": "hill", "name": "Hill", "links": ["nowhere"] }]""");
        (code, output) = Tales(modules, "module", "validate", campaign);
        Assert.NotEqual(0, code);
        Assert.True(output.Contains("reference.not-found", StringComparison.Ordinal), output);

        // The set check, once everything reads and resolves.
        modules.Write("tale/beacons.json", """
            [
              { "type": "beacon", "id": "hill", "name": "Hill" },
              { "type": "beacon", "id": "tower", "name": "hill" }
            ]
            """);
        (code, output) = Tales(modules, "module", "validate", campaign);
        Assert.NotEqual(0, code);
        Assert.Contains("beacon.unique_name", output, StringComparison.Ordinal);
        Assert.Contains("Another beacon is already called 'hill'.", output, StringComparison.Ordinal);

        modules.Write("tale/beacons.json", ThreeBeacons);
        (code, output) = Tales(modules, "module", "validate", campaign);
        Assert.True(code == 0, output);
    }

    [Fact]
    public void ADomainCommandRunsReportsFactsAndProjects()
    {
        using TempModules modules = new();
        (_, CampaignRunner runner) = Start(WriteBeacons(modules, ThreeBeacons));

        IReadOnlyList<PlayFact> lit = runner.Execute("light tale:hill", DeterministicRandom.Shared);
        Assert.True(lit.OfType<BeaconLitFact>().Any(), string.Join(" / ", lit.Select(fact => fact.Describe())));
        Assert.Equal(["tale:hill", "tale:tower"], lit.OfType<BeaconLitFact>().Select(fact => fact.Beacon));
        Assert.Equal("Hill is lit.", lit.OfType<BeaconLitFact>().First().Describe());

        IReadOnlyList<PlayFact> again = runner.Execute("light tale:tower", DeterministicRandom.Shared);
        Assert.Contains(again.OfType<RefusedFact>(), fact => fact.Reason == "Tower is already lit.");

        IReadOnlyList<PlayFact> unknown = runner.Execute("light tale:moon", DeterministicRandom.Shared);
        Assert.Contains(unknown.OfType<RefusedFact>(), fact => fact.Reason.Contains("no such beacon", StringComparison.Ordinal));

        // Words that aren't the domain's syntax go on to the host's own commands.
        IReadOnlyList<PlayFact> wrong = runner.Execute("light the way", DeterministicRandom.Shared);
        Assert.DoesNotContain(wrong, fact => fact is BeaconLitFact);
        Assert.Contains(wrong, fact => fact is RefusedFact);

        ProjectionSlice slice = Assert.Single(runner.Rules.Domains.Slices, slice => slice.Key == "beacons");
        string projected = slice.Project(new CampaignContext(runner, null, []))!.ToJsonString();
        Assert.Equal("""["tale:hill","tale:tower"]""", projected);
    }

    [Fact]
    public void ADomainStateSectionSavesAndLoadsAtItsVersion()
    {
        using TempModules modules = new();
        (ModuleSet set, CampaignRunner runner) = Start(WriteBeacons(modules, ThreeBeacons));
        runner.Execute("light tale:coast", DeterministicRandom.Shared);

        string json = SaveFile.ToJson(runner.State, set);
        using (JsonDocument save = JsonDocument.Parse(json))
        {
            JsonElement section = save.RootElement.GetProperty("sections").GetProperty("beacons");
            Assert.Equal(1, section.GetProperty("version").GetInt32());
            Assert.Equal("tale:coast", section.GetProperty("state").GetProperty("lit")[0].GetString());
            Assert.True(save.RootElement.GetProperty("sections").TryGetProperty("vault", out _));
        }

        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(json), "save.json", set, problems);
        Assert.Empty(problems);
        Assert.Equal(["tale:coast"], loaded!.Domains.Get(BeaconDomain.Section).Lit);

        // Another version, a missing section and an unknown one are refused, naming the section.
        string newer = Edit(json, sections => sections["beacons"]!["version"] = 2);
        Assert.Contains(Refusals(newer, set), problem => problem.JsonPath == "$.sections.beacons.version");

        string missing = Edit(json, sections => sections.Remove("beacons"));
        Assert.Contains(Refusals(missing, set), problem => problem.Message.Contains("beacons", StringComparison.Ordinal));

        string unknown = Edit(json, sections => sections["lanterns"] = new JsonObject { ["version"] = 1, ["state"] = new JsonObject() });
        Assert.Contains(Refusals(unknown, set), problem => problem.JsonPath == "$.sections.lanterns");

        // The section reads and writes alone too, for hosts that store it apart.
        BeaconState state = new();
        state.Lit.Add("tale:tower");
        byte[] bytes = StateSections.Write(BeaconDomain.Section, state);
        BeaconState read = (BeaconState)StateSections.Read(bytes, BeaconDomain.Section, set.Rules!, "beacons.json", problems)!;
        Assert.Empty(problems);
        Assert.Equal(["tale:tower"], read.Lit);
    }

    [Fact]
    public void ADomainGeneratorStepRunsInALayer()
    {
        using TempModules modules = new();
        WriteRingCave(modules);
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "dungeon"), [], domains: Domains);
        Assert.Empty(set.Diagnostics);
        Definition generator = set.Rules!.Find(DefinitionTypes.Generator, "cave", out _)!;

        GenCanvas canvas = GeneratorRunner.Run(set.Rules, new GenRequest(generator, 1, "main"), DeterministicRandom.Shared).Canvas;

        Assert.Equal(["######", "#....#", "#....#", "#....#", "######"], canvas.GlyphRows());

        // Without the domain, the step is unknown to module loading.
        ModuleSet plain = ModuleLoader.Load(Path.Combine(modules.Root, "dungeon"), [], domains: TalesDomains.Default);
        Assert.Contains(plain.Diagnostics, problem => problem.Message.Contains("beacon_ring", StringComparison.Ordinal));
    }

    [Fact]
    public void TalesPlayRunsADomainCommandAndKeepsItsStateAcrossASave()
    {
        using TempModules modules = new();
        string campaign = WriteBeacons(modules, ThreeBeacons);
        modules.Write("light.script", "light tale:hill\n");
        modules.Write("again.script", "light tale:tower\nlight tale:coast\n");

        (int code, string output) = Tales(modules, "play", "--campaign", campaign, "--script", "light.script", "--save", "beacons.save.json");
        Assert.True(code == 0, output);
        Assert.Contains("Hill is lit.", output, StringComparison.Ordinal);
        Assert.Contains("Tower is lit.", output, StringComparison.Ordinal);

        (code, output) = Tales(modules, "play", "--campaign", campaign, "--load", "beacons.save.json", "--script", "again.script", "--json");
        Assert.True(code == 0, output);
        Assert.Contains("Tower is already lit.", output, StringComparison.Ordinal);
        Assert.Contains("\"beacon\"", output, StringComparison.Ordinal);
        Assert.Contains("tale:coast", output, StringComparison.Ordinal);

        // Without the domain, the same campaign doesn't load.
        using StringWriter plain = new();
        Assert.NotEqual(0, TalesCli.Run(["play", "--campaign", campaign, "--script", "light.script"], plain, modules.Root));
        Assert.Contains("beacon", plain.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TalesGenRunsADomainGeneratorStep()
    {
        using TempModules modules = new();
        WriteRingCave(modules);

        (int code, string output) = Tales(modules, "gen", "run", "cave", "--module", "dungeon", "--seed", "1");
        Assert.True(code == 0, output);
        Assert.Contains("######", output, StringComparison.Ordinal);
        Assert.Contains("#....#", output, StringComparison.Ordinal);

        // --set checks the edited generator through a reload with the same domains.
        (code, output) = Tales(modules, "gen", "run", "cave", "--module", "dungeon", "--seed", "1", "--set", "$.layers[1].terrain=floor");
        Assert.True(code == 0, output);
        Assert.Contains("......", output, StringComparison.Ordinal);
        Assert.DoesNotContain("#....#", output, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRegistryRefusesClashesAndOrdersClockSteps()
    {
        InvalidOperationException twice = Assert.Throws<InvalidOperationException>(() => TalesDomains.Build([new BeaconDomain(), new BeaconDomain()]));
        Assert.Contains("'beacons' is registered twice", twice.Message, StringComparison.Ordinal);

        InvalidOperationException clash = Assert.Throws<InvalidOperationException>(() => TalesDomains.Build([new Imposter()]));
        InvalidOperationException builtIn = Assert.Throws<InvalidOperationException>(() => TalesDomains.Build([new Imposter(sectionId: "imposter", renderer: "vdtm")]));
        Assert.Contains("'vdtm' is built in", builtIn.Message, StringComparison.Ordinal);
        Assert.Contains("vault", clash.Message, StringComparison.Ordinal);

        DomainRegistry clocked = TalesDomains.Build([new Imposter(sectionId: "imposter"), new BeaconDomain()]);
        Assert.Equal(["tactics.party_fell", "tactics.held", "imposter.input", "tactics.think", "tactics.routes", "tactics.act", "flows.thrown", "flows.carried", "tactics.move", "tactics.fly", "continuous.movement", "beacons.smoulder", "automap.sweep", "voxels.props", "flows.fire", "flows.fronts", "flows.breath", "tactics.meet", "imposter.events"], clocked.ClockSteps.Select(step => step.Name));
        Assert.Equal(clocked.ClockWorkItems.OrderBy(work => work.Phase).Select(work => work.Name), clocked.ClockWorkItems.Select(work => work.Name));
        Assert.Equal(["scripts.timers", "simulations.groups"], clocked.ClockWorkItems.Where(work => work.Phase == ClockPhase.Events).TakeLast(2).Select(work => work.Name));
        Assert.Equal(GridWorldDomain.WorldId, clocked.World!.Id);
    }

    [Fact]
    public void TheGridWorldAnswersThroughTheSpatialSeam()
    {
        using TempModules modules = new();
        (_, CampaignRunner runner) = Start(WriteBeacons(modules, ThreeBeacons));
        Definition hall = runner.State.Area;
        ISpatialWorld world = runner.Rules.Domains.World!.Open(new CampaignContext(runner, null, []));

        Assert.True(world.Contains(GridWorld.Point(hall, 1, 0)));
        Assert.False(world.Contains(GridWorld.Point(hall, 2, 0)));
        Assert.True(world.InSight(GridWorld.Point(hall, 0, 0), GridWorld.Point(hall, 1, 0)));
        Assert.Equal(1, world.Distance(GridWorld.Point(hall, 0, 0), GridWorld.Point(hall, 1, 0)));

        WorldPose start = new(GridWorld.Point(hall, 0, 0), 90);
        Assert.False(world.Propose("party", start, new WorldPose(GridWorld.Point(hall, 1, 0), 90)).Blocked);
        MoveResult wall = world.Propose("party", start, new WorldPose(GridWorld.Point(hall, 0, -1), 0));
        Assert.True(wall.Blocked);
        Assert.Equal(start, wall.Reached);
        Assert.True(world.Propose("party", start, new WorldPose(GridWorld.Point(hall, 1, 1), 90)).Blocked);
    }

    private static void WriteRingCave(TempModules modules)
    {
        Rules.WriteSmallRuleset(modules);
        modules.Module("dungeon", "extension", requires: TempModules.Require("rules", "^0.1.0"));
        modules.Write("dungeon/cave.json", """
            {
              "type": "generator",
              "id": "cave",
              "size": [6, 5],
              "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
              "layers": [
                { "id": "open", "step": "fill", "terrain": "floor" },
                { "id": "edge", "step": "beacon_ring", "terrain": "rock" }
              ],
              "emit": { "view": "first_person" }
            }
            """);
    }

    private static List<ModuleDiagnostic> Refusals(string json, ModuleSet set)
    {
        List<ModuleDiagnostic> problems = [];
        Assert.Null(SaveFile.Read(Encoding.UTF8.GetBytes(json), "save.json", set, problems));
        return problems;
    }

    private static string Edit(string json, Action<JsonObject> change)
    {
        JsonObject root = JsonNode.Parse(json)!.AsObject();
        change(root["sections"]!.AsObject());
        return root.ToJsonString();
    }

    /// <summary>A domain that registers the vault's section again, a built-in renderer kind, or clock steps around the beacons'.</summary>
    private sealed class Imposter(string sectionId = "vault", string? renderer = null) : ITalesDomain
    {
        public string Id => "imposter";

        public string Description => "Test clashes.";

        public void Register(DomainRegistration domain)
        {
            domain.StateSection(new EmptySection(sectionId));
            if (renderer is not null)
            {
                domain.RendererKind(new RendererKind(renderer, RendererSubject.Figure, "Clashes."));
            }

            domain.ClockStep(new ClockStep(ClockPhase.Events, "imposter.events", (context, tick) => { }));
            domain.ClockStep(new ClockStep(ClockPhase.Input, "imposter.input", (context, tick) => { }));
        }
    }

    private sealed class EmptySection(string id) : StateSection<object>
    {
        public override string Id => id;

        public override int Version => 1;

        public override object Create() => new();

        public override void Write(Utf8JsonWriter writer, object state)
        {
        }

        public override object Read(JsonElement json, StateReadContext context) => new();
    }
}
