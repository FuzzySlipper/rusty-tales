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
            new("burn_ms", new IntegerKind(), false, "How long the beacon burns once lit, in game milliseconds; it burns on without it."),
            new("area", new ReferenceKind("area"), false, "Optional area where this beacon stands spatially."),
            new("at", new ListKind(new NumberKind(), 2), false, "Optional [x, y] cell or world coordinate in its area."),
            new("tags", new ListKind(new TextKind()), false, "Optional static tags carried by this beacon."),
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
        domain.Fact("beacon_out", "A beacon burned out.");
        domain.ClockStep(new ClockStep(ClockPhase.Effects, "beacons.smoulder", Smoulder));
        domain.TargetProvider(new BeaconTargetProvider());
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

    /// <summary>
    /// Each clock step a beacon with fuel burns one step's worth, and on a roll
    /// of 1 in 20 it gutters and burns 100 ms more. Held bellows (<c>hold bellows</c>)
    /// keep every beacon burning without fuel. A beacon out of fuel goes out.
    /// </summary>
    private static void Smoulder(DomainContext context, ClockTick tick)
    {
        if (tick.Held.Contains("bellows"))
        {
            return;
        }

        BeaconState state = context.State.Get(Section);
        foreach (string id in state.Fuel.Keys.Order(StringComparer.Ordinal).ToList())
        {
            int burn = tick.StepMs + (context.Dice.Roll(1, 20) == 1 ? 100 : 0);
            int left = state.Fuel[id] - burn;
            if (left > 0)
            {
                state.Fuel[id] = left;
                continue;
            }

            state.Fuel.Remove(id);
            state.Lit.Remove(id);
            IDefinition beacon = context.Definitions.Find("beacon", id)!;
            context.Emit(new BeaconOutFact(id, DefinitionJson.Text(beacon, "name")!, tick.EndMs));
        }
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

        public override void Run(DomainContext context, IDefinition? beacon) => LightChain(context, beacon!);
    }

    internal static void LightChain(DomainContext context, IDefinition beacon)
    {
        HashSet<string> lit = context.State.Get(Section).Lit;
        Queue<IDefinition> next = new([beacon]);
        while (next.TryDequeue(out IDefinition? current))
        {
            if (!lit.Add(current.QualifiedId))
            {
                continue;
            }

            context.Emit(new BeaconLitFact(current.QualifiedId, DefinitionJson.Text(current, "name")!));
            if (current.Json.TryGetProperty("burn_ms", out JsonElement burn))
            {
                context.State.Get(Section).Fuel[current.QualifiedId] = burn.GetInt32();
            }

            if (current.Json.TryGetProperty("links", out JsonElement links))
            {
                for (int i = 0; i < links.GetArrayLength(); i++)
                {
                    next.Enqueue(context.Definitions.Reference(current, $"$.links[{i}]"));
                }
            }
        }
    }

    /// <summary>SDK-only <see cref="IWorldTargetProvider"/> proving a domain referencing only <c>RustyTales.Sdk</c> can register addressable spatial targets and receive systemic stimuli.</summary>
    private sealed class BeaconTargetProvider : IWorldTargetProvider
    {
        public string Id => "beacons.targets";

        public IReadOnlyList<string> Prefixes => ["beacon"];

        public WorldTarget? Resolve(DomainContext context, string place)
        {
            if (!place.StartsWith("beacon:", StringComparison.Ordinal))
            {
                return null;
            }

            string id = place[7..];
            return context.Definitions.Find("beacon", id) is IDefinition beacon
                ? ToTarget(context, beacon)
                : null;
        }

        public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId)
        {
            foreach (IDefinition beacon in context.Definitions.OfType("beacon"))
            {
                if (AreaOf(context, beacon) == areaId && PositionOf(beacon, areaId) is not null)
                {
                    yield return ToTarget(context, beacon);
                }
            }
        }

        private static string? AreaOf(DomainContext context, IDefinition beacon) =>
            beacon.Json.TryGetProperty("area", out _)
                ? context.Definitions.Reference(beacon, "$.area").QualifiedId
                : null;

        private static WorldPoint? PositionOf(IDefinition beacon, string areaId)
        {
            if (!beacon.Json.TryGetProperty("at", out JsonElement at) || at.ValueKind != JsonValueKind.Array || at.GetArrayLength() < 2)
            {
                return null;
            }

            return new WorldPoint(areaId, at[0].GetDouble(), at[1].GetDouble(), 0);
        }

        private static WorldTarget ToTarget(DomainContext context, IDefinition beacon)
        {
            string? areaId = AreaOf(context, beacon);
            WorldPoint? pos = areaId is not null ? PositionOf(beacon, areaId) : null;
            HashSet<string> tags = new(StringComparer.OrdinalIgnoreCase) { "beacon" };
            if (beacon.Json.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement t in tagsEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                    {
                        tags.Add(t.GetString()!);
                    }
                }
            }

            return new WorldTarget
            {
                Place = $"beacon:{beacon.QualifiedId}",
                Name = DefinitionJson.Text(beacon, "name")!,
                Kind = "beacon",
                LocalId = beacon.Id,
                DefinitionId = beacon.QualifiedId,
                AreaId = areaId,
                Position = pos,
                Tags = tags,
                OnStimulusDelivered = delivery =>
                {
                    if (delivery.EffectiveAmount > 0m
                        && (delivery.StimulusId.EndsWith(":fire", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(delivery.StimulusId, "fire", StringComparison.OrdinalIgnoreCase)))
                    {
                        LightChain(delivery.Context, beacon);
                    }
                },
            };
        }
    }
}

/// <summary>Which beacons are lit.</summary>
public sealed class BeaconState
{
    public HashSet<string> Lit { get; } = new(StringComparer.Ordinal);

    /// <summary>The fuel left, in game milliseconds, of lit beacons that burn out.</summary>
    public Dictionary<string, int> Fuel { get; } = new(StringComparer.Ordinal);
}

/// <summary>The beacons' save section: <c>{ "lit": ["module:id", ...], "fuel": { "module:id": ms } }</c>.</summary>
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
        if (state.Fuel.Count > 0)
        {
            writer.WriteStartObject("fuel");
            foreach ((string id, int ms) in state.Fuel.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteNumber(id, ms);
            }

            writer.WriteEndObject();
        }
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

        if (json.TryGetProperty("fuel", out JsonElement fuel))
        {
            foreach (JsonProperty entry in fuel.EnumerateObject())
            {
                if (state.Lit.Contains(entry.Name) && entry.Value.TryGetInt32(out int ms) && ms > 0)
                {
                    state.Fuel[entry.Name] = ms;
                }
                else
                {
                    context.Error($"$.fuel.{entry.Name}", "fuel names a lit beacon and its milliseconds left.");
                }
            }
        }

        return state;
    }
}

public sealed record BeaconOutFact(string Beacon, string Name, long AtMs) : PlayFact
{
    public override string Kind => "beacon_out";

    public override (string Key, object Value)? Details => ("beacon", new { id = Beacon, name = Name, at_ms = AtMs });

    public override string Describe() => $"{Name} burns out at {AtMs} ms.";
}

public sealed record BeaconLitFact(string Beacon, string Name) : PlayFact
{
    public override string Kind => "beacon_lit";

    public override (string Key, object Value)? Details => ("beacon", new { id = Beacon, name = Name });

    public override string Describe() => $"{Name} is lit.";
}
