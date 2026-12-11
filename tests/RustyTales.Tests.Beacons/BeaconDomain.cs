using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Tests.Beacons;

/// <summary>
/// Signal beacons: a definition type, a text command that lights one (and
/// every beacon it links to), a fact, a versioned state section, a projection
/// slice, a clock step, a generator step and a figure renderer kind. It knows nothing of parties,
/// grids, characters or events.
/// </summary>
public sealed class BeaconDomain : ITalesDomain
{
    public static BeaconSection Section { get; } = new();

    public static DefinitionType Beacon { get; } = new(
        "beacon",
        "A signal beacon. Lighting one lights every beacon it links to.",
        [
            new("name", new TextKind(), true, "What the beacon is called."),
            new("links", new ListKind(new ReferenceKind("beacon")), false, "Beacons this one lights in turn."),
        ],
        """{ "type": "beacon", "id": "hill", "name": "Hill beacon", "links": ["tower"] }""");

    public static DefinitionType Ring { get; } = new(
        "beacon_ring",
        "Sets every cell on the canvas border to a terrain.",
        [new("terrain", new TextKind(), true, "The terrain to set, one the generator declares.")],
        """{ "id": "edge", "step": "beacon_ring", "terrain": "rock" }""");

    public string Id => "beacons";

    public string Description => "Signal beacons, a test domain with no RPG code.";

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(Beacon);
        domain.ReadCheck("beacon", null, "beacon.self_link", (beacon, report) =>
        {
            if (beacon.Json.TryGetProperty("links", out JsonElement links))
            {
                int index = 0;
                foreach (JsonElement link in links.EnumerateArray())
                {
                    if (link.GetString() == beacon.Id)
                    {
                        report($"$.links[{index}]", "A beacon can't link to itself.");
                    }

                    index++;
                }
            }
        });
        domain.SetCheck("beacon.unique_name", (definitions, report) =>
        {
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            foreach (IDefinition beacon in definitions.OfType("beacon"))
            {
                string name = DefinitionJson.Text(beacon, "name")!;
                if (!names.Add(name))
                {
                    (string module, string file, string path) = beacon.DiagnosticLocation("$.name");
                    report(new ModuleDiagnostic("beacon.unique_name", $"Another beacon is already called '{name}'.", module, file, path));
                }
            }
        });
        domain.StateSection(Section);
        domain.Command(new LightCommand());
        domain.Fact("beacon_lit", "A beacon caught light.");
        domain.ProjectionSlice(new ProjectionSlice("beacons", context =>
            new JsonArray(context.State.Get(Section).Lit.Order(StringComparer.Ordinal).Select(id => (JsonNode)id).ToArray())));
        domain.ClockStep(new ClockStep(ClockPhase.Effects, "beacons.smoulder", (context, tick) => { }));
        domain.RendererKind(new RendererKind("beacon_flame", RendererSubject.Figure, "A beacon's flame, drawn as particles over a model."));
        domain.GeneratorStep(new GeneratorStep(Ring, layer =>
        {
            GenTerrain terrain = layer.Terrain("terrain");
            GenCanvas canvas = layer.Canvas;
            for (int y = 0; y < canvas.Height; y++)
            {
                for (int x = 0; x < canvas.Width; x++)
                {
                    if (x == 0 || y == 0 || x == canvas.Width - 1 || y == canvas.Height - 1)
                    {
                        canvas.SetTerrain(x, y, terrain);
                    }
                }
            }
        }));
    }

    /// <summary><c>light &lt;beacon&gt;</c>: lights a beacon (<c>module:id</c>) and every beacon it links to.</summary>
    private sealed class LightCommand : Command<IDefinition?>
    {
        public override string Verb => "light";

        public override IReadOnlyList<string> Syntax => ["light <beacon>"];

        public override string Description => "Lights a beacon and every beacon it links to.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IDefinition? payload)
        {
            payload = null;
            if (words.Count != 2)
            {
                return false;
            }

            payload = context.Definitions.Find("beacon", words[1]);
            return true;
        }

        public override string? Refusal(DomainContext context, IDefinition? beacon)
        {
            if (beacon is null)
            {
                return "there is no such beacon; name one as module:id.";
            }

            return context.State.Get(Section).Lit.Contains(beacon.QualifiedId) ? $"{DefinitionJson.Text(beacon, "name")} is already lit." : null;
        }

        public override void Run(DomainContext context, IDefinition? beacon)
        {
            HashSet<string> lit = context.State.Get(Section).Lit;
            Queue<IDefinition> next = new([beacon!]);
            while (next.TryDequeue(out IDefinition? current))
            {
                if (!lit.Add(current.QualifiedId))
                {
                    continue;
                }

                context.Emit(new BeaconLitFact(current.QualifiedId, DefinitionJson.Text(current, "name")!));
                if (current.Json.TryGetProperty("links", out JsonElement links))
                {
                    for (int i = 0; i < links.GetArrayLength(); i++)
                    {
                        next.Enqueue(context.Definitions.Reference(current, $"$.links[{i}]"));
                    }
                }
            }
        }
    }
}

/// <summary>Which beacons are lit.</summary>
public sealed class BeaconState
{
    public HashSet<string> Lit { get; } = new(StringComparer.Ordinal);
}

/// <summary>The beacons' save section: <c>{ "lit": ["module:id", ...] }</c>.</summary>
public sealed class BeaconSection : StateSection<BeaconState>
{
    public override string Id => "beacons";

    public override int Version => 1;

    public override BeaconState Create() => new();

    public override void Write(Utf8JsonWriter writer, BeaconState state)
    {
        writer.WriteStartArray("lit");
        foreach (string id in state.Lit.Order(StringComparer.Ordinal))
        {
            writer.WriteStringValue(id);
        }

        writer.WriteEndArray();
    }

    public override BeaconState Read(JsonElement json, StateReadContext context)
    {
        BeaconState state = new();
        if (!json.TryGetProperty("lit", out JsonElement lit) || lit.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.lit", "lit must be an array of beacon IDs.");
            return state;
        }

        int index = 0;
        foreach (JsonElement id in lit.EnumerateArray())
        {
            if (id.ValueKind == JsonValueKind.String && context.Definitions.Find("beacon", id.GetString()!) is not null)
            {
                state.Lit.Add(id.GetString()!);
            }
            else
            {
                context.Error($"$.lit[{index}]", $"{id} is not a loaded beacon.");
            }

            index++;
        }

        return state;
    }
}

public sealed record BeaconLitFact(string Beacon, string Name) : PlayFact
{
    public override string Kind => "beacon_lit";

    public override (string Key, object Value)? Details => ("beacon", new { id = Beacon, name = Name });

    public override string Describe() => $"{Name} is lit.";
}
