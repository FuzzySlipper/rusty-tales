using System.Globalization;
using System.Text;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using static RustyTales.Core.Domains.Flows.FlowFields;

namespace RustyTales.Core.Domains.Flows;

/// <summary>
/// What runs through a voxel area's rooms, doors and holes: smoke, heat and water, fire, the fronts of charges and
/// currents. It holds what gives them (<c>area.flows</c>, the events and operations it registers), what they do to
/// sight, walking and whoever they come to, and what a save keeps of them. The Engine moves them, in the host that
/// shows the area (<see cref="IAreaFlows"/>). Without one the air is clear, the floor dry and nothing burns.
/// </summary>
public sealed class FlowsDomain : ITalesDomain
{
    public const string FieldName = "flows";

    private const string Rule = "area.flows";

    /// <summary>How high over their feet heat and the front of a charge meet someone, in world units.</summary>
    public const double ChestHeight = 1.2;

    private static Field[] SmokeFields(bool placed) =>
    [
        .. Placed(placed),
        new("heat", new NumberKind(), false, "Kilowatts it gives: a waste-paper basket 50, an armchair 2000. Warm air rises and drives the smoke. Below 0 it cools."),
        new("smoke", new NumberKind(), false, "Grams of smoke a second: burning wood gives 1 to 2 for each 1000 kW, foam and oil up to 10."),
        FxField,
        SoundField,
        On("Whether it gives anything."),
    ];

    private static Field[] WaterFields(bool placed) =>
    [
        .. Placed(placed),
        new("rate", new NumberKind(), false, "Litres a second: a garden hose 0.3, a burst main 100. Below 0 it drains what stands higher than its foot."),
        FxField,
        SoundField,
        On("Whether it runs."),
    ];

    private static readonly ObjectKind PuffKind = new(
    [
        .. Box,
        new("smoke", new NumberKind(), true, "Grams of smoke: 30 fill a room of 6 by 6 cells so that nobody sees across it."),
        new("heat", new NumberKind(), false, "Kilojoules of heat with it (default 0)."),
    ]);

    internal static readonly ObjectKind PourKind = new(
    [
        .. Box,
        new("litres", new NumberKind(), true, "How much. Below 0 it is taken out, and never more than there is."),
    ]);

    /// <summary>A smoke source in a save.</summary>
    internal static ObjectKind SavedSmokeKind { get; } = new([.. SmokeFields(placed: true), UntilField]);

    /// <summary>A water source in a save.</summary>
    internal static ObjectKind SavedWaterKind { get; } = new([.. WaterFields(placed: true), UntilField]);

    /// <summary>The <c>flows</c> block of an area.</summary>
    public static ObjectKind AreaFieldKind { get; } = new(
    [
        new("smoke", new ObjectKind(
        [
            new("color", new TextKind(), false, "What colour it is, #rgb or #rrggbb. Defaults to dark grey."),
            new("hides", new NumberKind(), false, "Square metres a gram of it hides: 8.7 is smoke from flames (the default), steam and dust are less."),
            new("sight_threshold", new NumberKind(), false, $"The share of light, 0 to 1, below which smoke hides what is behind it from everyone, player's figures and foes alike. Defaults to {AreaFlows.DefaultThreshold.ToString(CultureInfo.InvariantCulture)}; 0 for smoke that is only to look at."),
            new("settles", new NumberKind(), false, $"Seconds in which half of it settles or is drawn off (default {AreaFlows.DefaultSettles.ToString(CultureInfo.InvariantCulture)}). Rooms that nothing leads out of stay clear with less."),
            new("sources", new ListKind(new ObjectKind(SmokeFields(placed: true))), false, "What smokes or burns there from the start."),
        ]), false, "Smoke and heat. Present, even empty, when anything in the area may smoke."),
        new("water", new ObjectKind(
        [
            new("color", new TextKind(), false, "What colour deep water is, #rgb or #rrggbb."),
            new("clear", new NumberKind(), false, "Metres in which half of the light through it is gone (default 1.6)."),
            new("fills", new ListKind(new ObjectKind(
            [
                new("min", PointKind, true, "The box's lowest corner, [x, y, z] in world units."),
                new("max", PointKind, true, "Its highest corner. The water stands as high as this."),
            ])), false, "Boxes of water that has long stood there: a tank, a flooded cellar. What holds it is the area's voxels."),
            new("sources", new ListKind(new ObjectKind(WaterFields(placed: true))), false, "What runs there from the start."),
            FlowSound.Field("fall_sound", "A loop heard where water falls on something, wherever that is, and the louder the more of it falls and the deeper."),
            new("wade", new ReferenceKind("asset", "sound"), false, "The sound of the party's steps where the water is deep enough to slow them, in place of the footstep of its sound cues."),
        ]), false, "Water. Present, even empty, when anything in the area may be flooded."),
        new("wading", new ObjectKind(
        [
            new("from", new NumberKind(), false, "The depth up to which water slows nobody (default 0.12)."),
            new("to", new NumberKind(), false, "The depth from which it slows no more (default 1.1)."),
            new("speed", new NumberKind(), false, "The share of their speed left at that depth, 0 to 1 (default 0.4)."),
            new("carries", new NumberKind(), false, "The share of the water's own speed that takes them along at that depth, 0 to 1 (default 0: it moves nobody). Only in a \"continuous\" area, and not while turns are taken."),
            Drowning.Block,
        ]), false, "How water slows and carries whoever stands in it, and what it does to whoever is under it for too long, the party and its foes alike."),
        Fires.Block,
        Blows.Block,
        new("wind", PointKind, false, "Optional outside wind vector [east, south, up] in metres a second driving cross-ventilation draughts, smoke clearing and exterior smoke drift."),
    ]);

    /// <summary>The <c>flows</c> block of a generator's <c>emit</c>: the same sources, by the feature they stand on.</summary>
    public static ObjectKind EmittedKind { get; } = new(
    [
        new("smoke", new MapKind(new TextKind(), Emitted(SmokeFields(placed: false))), false, "Feature names to the smoke source at every feature of that kind."),
        new("water", new MapKind(new TextKind(), Emitted(WaterFields(placed: false))), false, "Feature names to the water source at every feature of that kind."),
        new("fire", new MapKind(new TextKind(), Emitted(Fires.Fields(placed: false))), false, "Feature names to the fire source at every feature of that kind."),
        new("fills", new MapKind(new TextKind(), new ObjectKind(
        [
            new("size", PointKind, true, "How wide, deep and high the water in it stands, [east, south, up] in world units; turned with the feature's voxel prop."),
            new("height", new NumberKind(), false, "The water's foot above the cell's floor (default 0)."),
        ])), false, "Feature names to the box of standing water at every feature of that kind: what a tank holds."),
    ]);

    private static ObjectKind Emitted(Field[] fields) => new(
    [
        .. fields.Where(field => field.Name != "pos").Select(field => field.Name == "id" ? field with { Required = false, Description = "Its name in the area, numbered when there are several. Defaults to the feature's." } : field),
        new("height", new NumberKind(), false, "Its middle above the cell's floor in world units (default 0.5)."),
    ]);

    public static DefinitionType SetSmokeOp { get; } = new(
        "set_smoke",
        "Starts, changes or stops something that gives heat and smoke in an area with flows.smoke. Fields left out stay as they were, except that it is on again unless \"on\" is false, and only \"seconds\" given here stops it. Saved with the game.",
        [.. SmokeFields(placed: false), SecondsField, AreaField],
        """{ "op": "set_smoke", "id": "generator", "pos": [12.5, 8.5, 0.6], "heat": 400, "smoke": 4, "seconds": 60 }""");

    public static DefinitionType SetWaterOp { get; } = new(
        "set_water",
        "Starts, changes or stops something that gives or drains water in an area with flows.water. Fields left out stay as they were, except that it is on again unless \"on\" is false, and only \"seconds\" given here stops it. Saved with the game.",
        [.. WaterFields(placed: false), SecondsField, AreaField],
        """{ "op": "set_water", "id": "main", "pos": [4.5, 3.5, 1.8], "rate": 90, "seconds": 40 }""");

    public static DefinitionType PuffSmokeOp { get; } = new(
        "puff_smoke",
        "Lets smoke and heat into the air at once: a grenade, a burst pipe. In an area where the party is not it does nothing.",
        [.. PuffKind.Fields, AreaField],
        """{ "op": "puff_smoke", "pos": [6.5, 4.5, 0.5], "smoke": 30 }""");

    public static DefinitionType PourWaterOp { get; } = new(
        "pour_water",
        "Puts water into an area at once, or takes it out. Where the party is not, it waits until they come. Saved with the game.",
        [.. PourKind.Fields, AreaField],
        """{ "op": "pour_water", "pos": [6.5, 4.5, 0.5], "litres": 200 }""");

    public static DefinitionType SetWindOp { get; } = new(
        "set_wind",
        "Overrides an area's outside wind vector [east, south, up] in m/s for voxel flows, fire draughts, and exterior smoke drift, or resets it to the authored wind. Saved with the game.",
        [
            new("wind", PointKind, false, "Outside wind vector [east, south, up] in m/s (required unless reset is true)."),
            new("reset", new BooleanKind(), false, "If true, clears the runtime wind override and restores authored wind."),
            AreaField,
        ],
        """{ "op": "set_wind", "wind": [4, 0, 0] }""");

    public static DefinitionType SetFlowsOp { get; } = new(
        "set_flows",
        "Starts, changes or stops smoke, water and fire sources, lets smoke/water/flames/oil covers loose, and updates outside wind in an area with \"flows\" from a script. Saved with the game.",
        [
            AreaField,
            new("smoke", new ListKind(new ObjectKind([.. SmokeFields(placed: false), SecondsField])), false, "Smoke sources, as the set_smoke operation takes them."),
            new("water", new ListKind(new ObjectKind([.. WaterFields(placed: false), SecondsField])), false, "Water sources, as the set_water operation takes them."),
            new("fire", new ListKind(new ObjectKind([.. Fires.Fields(placed: false), SecondsField])), false, "Fire sources, as the set_fire operation takes them."),
            new("puffs", new ListKind(PuffKind), false, "Smoke let in at once, as the puff_smoke operation takes it."),
            new("pours", new ListKind(PourKind), false, "Water put in at once, as the pour_water operation takes it."),
            new("flares", new ListKind(Fires.FlareKind), false, "Flames let loose at once, as the flare operation takes them."),
            new("douses", new ListKind(Fires.DouseKind), false, "Fires put out at once, as the douse operation takes them."),
            new("covers", new ListKind(Fires.CoverKind), false, "Unlit fuel spills laid onto solid surfaces, as the spill_fuel operation takes them."),
            new("wind", PointKind, false, "Replacement outside wind vector [east, south, up] in m/s."),
            new("reset_wind", new BooleanKind(), false, "If true, clears any runtime wind override and restores authored wind."),
        ],
        """{ "op": "set_flows", "wind": [4, 0, 0] }""");

    /// <summary>What sources and bursts the operations give, as one event for data without a script.</summary>
    public static DefinitionType SetFlowsEvent { get; } = new(
        "set_flows",
        "Starts, changes or stops smoke, water and fire sources in an area with \"flows\", and lets smoke, water or flames in at once: what a machine or a tank does when it breaks.",
        [
            AreaField,
            new("smoke", new ListKind(new ObjectKind([.. SmokeFields(placed: false), SecondsField])), false, "Smoke sources, as the set_smoke operation takes them."),
            new("water", new ListKind(new ObjectKind([.. WaterFields(placed: false), SecondsField])), false, "Water sources, as the set_water operation takes them."),
            new("fire", new ListKind(new ObjectKind([.. Fires.Fields(placed: false), SecondsField])), false, "Fire sources, as the set_fire operation takes them."),
            new("puffs", new ListKind(PuffKind), false, "Smoke let in at once, as the puff_smoke operation takes it."),
            new("pours", new ListKind(PourKind), false, "Water put in at once, as the pour_water operation takes it."),
            new("flares", new ListKind(Fires.FlareKind), false, "Flames let loose at once, as the flare operation takes them."),
            new("douses", new ListKind(Fires.DouseKind), false, "Fires put out at once, as the douse operation takes them."),
            new("covers", new ListKind(Fires.CoverKind), false, "Unlit fuel spills laid onto solid surfaces, as the spill_fuel operation takes them."),
            new("wind", PointKind, false, "Replacement outside wind vector [east, south, up] in m/s."),
            new("text", new TextKind(), false, "Narration emitted with it."),
            EventTypes.Next, EventTypes.Picture, EventTypes.Sound, EventTypes.Music,
        ],
        """{ "type": "event", "id": "boiler_bursts", "kind": "set_flows", "smoke": [{ "id": "boiler", "pos": [12.5, 8.5, 0.6], "heat": 300, "smoke": 5, "seconds": 45 }], "text": "The boiler bursts open." }""");

    public string Id => FieldName;

    public string Description => "Smoke, water, fire, the fronts of charges and currents that run through a voxel area's rooms, doors and holes, and what they do to sight, walking and whoever they come to.";

    public static FlowState StateOf(DomainState state) => FeaturesDomain.StateOf(state).Flows;

    public void Register(DomainRegistration domain)
    {
        domain.SetCheck(Rule, Check);
        domain.Kind(new DefinitionKind("event", SetFlowsEvent, RunSetFlows));
        domain.ScriptOperation(new ScriptOperation(SetSmokeOp, (context, json) => SetSmoke(CampaignContext.Of(context), AreaOf(context, json), json, NamesOf(context))));
        domain.ScriptOperation(new ScriptOperation(SetWaterOp, (context, json) => SetWater(CampaignContext.Of(context), AreaOf(context, json), json, NamesOf(context))));
        domain.ScriptOperation(new ScriptOperation(PuffSmokeOp, (context, json) => Puff(CampaignContext.Of(context), AreaOf(context, json), json)));
        domain.ScriptOperation(new ScriptOperation(PourWaterOp, (context, json) => Pour(CampaignContext.Of(context), AreaOf(context, json), json)));
        domain.ScriptOperation(new ScriptOperation(SetWindOp, (context, json) => SetWind(CampaignContext.Of(context), AreaOf(context, json), json)));
        domain.ScriptOperation(new ScriptOperation(SetFlowsOp, (context, json) => ApplySetFlowsOp(CampaignContext.Of(context), AreaOf(context, json), json, NamesOf(context))));
        Fires.Register(domain);
        Blows.Register(domain);
        Drowning.Register(domain);
        domain.ClockStep(new ClockStep(ClockPhase.Movement, "flows.carried", (context, tick) => Carry(CampaignContext.Of(context), tick)));
        domain.Command(new FlowsCommand());
    }

    /// <summary>The host's smoke and water when they run in <paramref name="area"/>, else null.</summary>
    public static IAreaFlows? In(CampaignRunner runner, Definition area) =>
        runner.Flows is IAreaFlows flows && flows.Area == area.QualifiedId ? flows : null;

    /// <summary>A throw of the campaign's dice, for a host to lay something out by that play goes on from.</summary>
    internal static ulong SeedOf(CampaignContext campaign) => (ulong)campaign.Dice.Roll(1, int.MaxValue);

    /// <summary>Everyone in <paramref name="area"/>, by the ID the world knows them by, and where their feet are.</summary>
    public static IEnumerable<(string Id, WorldPoint Feet)> Everyone(CampaignRunner runner, Definition area)
    {
        bool cells = !ContinuousAreaConfig.IsContinuous(area);
        foreach (WorldOccupant occupant in runner.World.Occupants(area.QualifiedId))
        {
            WorldPoint at = occupant.Pose.Point;
            yield return (occupant.Id, cells ? at with { X = at.X + 0.5, Y = at.Y + 0.5, Z = runner.World.Ground(at) } : at);
        }
    }

    /// <summary>
    /// Takes <paramref name="all"/> of <paramref name="area"/> one after the other, for as long as the party is there.
    /// What befalls the one the player is makes the next of the squad go on as the party, so each comes by the ID they
    /// have when it is their turn: nobody is left out, and nobody comes twice.
    /// </summary>
    internal static IEnumerable<(string Id, T What)> InTurn<T>(CampaignContext campaign, Definition area, IReadOnlyList<(string Id, T What)> all)
    {
        bool squad = ContinuousAreaConfig.IsContinuous(area) && TacticsArea.Find(campaign.Definitions, area.QualifiedId)?.Companions is { Enabled: true };
        string? led = Leaders();
        foreach ((string id, T what) in all)
        {
            if (campaign.Campaign.Ended || campaign.Campaign.Area != area)
            {
                yield break;
            }

            string? leads = Leaders();
            yield return (led is null || leads is null || leads == led ? id : id == GridWorld.Party ? led : id == leads ? GridWorld.Party : id, what);
        }

        // The body the leader of a squad has while another of them leads.
        string? Leaders() =>
            squad && TacticsDomain.ActiveLeader(campaign.Campaign) is Characters.Character leader ? TacticsArea.CompanionBodyId(leader.Id) : null;
    }

    /// <summary>Whether smoke hides <paramref name="to"/> from <paramref name="from"/>, by the area's own threshold.</summary>
    public static bool Hidden(CampaignRunner runner, Definition area, WorldPoint from, WorldPoint to) =>
        In(runner, area) is IAreaFlows flows
        && AreaFlows.Of(area)?.Smoke is { Threshold: > 0 } smoke
        && flows.SeenThrough(from, to) < smoke.Threshold;

    /// <summary>The same between two cells, from eye to eye.</summary>
    public static bool HiddenOnGrid(CampaignRunner runner, Definition area, (int X, int Y) from, (int X, int Y) to)
    {
        if (In(runner, area) is null)
        {
            return false;
        }

        return Hidden(runner, area, EyeAt(from), EyeAt(to));

        WorldPoint EyeAt((int X, int Y) cell)
        {
            WorldPoint feet = new(area.QualifiedId, cell.X, cell.Y);
            return new WorldPoint(area.QualifiedId, cell.X + 0.5, cell.Y + 0.5, runner.World.Ground(feet) + EyesOver(area));
        }
    }

    /// <summary>How high eyes stand over a voxel area's floor, in cells.</summary>
    internal static double EyesOver(Definition area)
    {
        const double defaultCellMetres = 3, halfACell = 0.5;
        JsonElement voxels = area.Json.GetProperty("voxels");
        return voxels.OptionalDouble("eye_height") is double metres
            ? metres / (voxels.OptionalDouble("cell_size") ?? defaultCellMetres)
            : halfACell;
    }

    /// <summary>What water does to whoever stands at <paramref name="feet"/>. While turns are taken it carries nobody.</summary>
    public static Footing Wading(CampaignRunner runner, Definition area, WorldPoint feet)
    {
        // The voxel under the feet is solid, so it is asked just over it.
        const double overFloor = 0.05;
        if (In(runner, area) is not IAreaFlows flows || AreaFlows.Of(area) is not { Water: not null } rules
            || flows.Water(feet with { Z = feet.Z + overFloor }) is not { Depth: > 0 } water)
        {
            return Footing.Dry;
        }

        Footing footing = rules.Wading.At(water with { Depth = water.Depth + overFloor });
        return footing.Carried && TurnsAreTaken(runner) ? footing with { AlongX = 0, AlongY = 0 } : footing;
    }

    private static bool TurnsAreTaken(CampaignRunner runner) =>
        Tactics.TacticsDomain.Find(runner.State.Domains) is { Pacing.IsHolding: true };

    /// <summary>Moves on everyone but the party whom a current has. The party's own steps see to it.</summary>
    private static void Carry(CampaignContext context, ClockTick tick)
    {
        const double millisecondsPerSecond = 1000;
        Definition area = context.Campaign.Area;
        if (AreaFlows.Of(area) is { Water: not null, Wading.Carries: > 0 } && In(context.Runner, area) is not null && ContinuousAreaConfig.IsContinuous(area))
        {
            context.World()?.Carry(tick.StepMs / millisecondsPerSecond);
        }
    }

    internal static Definition AreaOf(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return json.OptionalText("area") is not string id
            ? campaign.Campaign.Area
            : campaign.Rules.Find(DefinitionTypes.Area, id.Trim(), out _) ?? throw new ScriptValueException($"\"{id}\" isn't a loaded area.");
    }

    /// <summary>What the module whose script applies an operation means by the names in it.</summary>
    /// <exception cref="ScriptValueException">It has nothing of that name.</exception>
    internal static FlowNames NamesOf(DomainContext context)
    {
        Rules.RuleSet rules = CampaignContext.Of(context).Rules;
        return (field, id) =>
        {
            string? problem = null;
            Definition? named = field == "fx" ? rules.Find(DefinitionTypes.Fx, id, out problem, context.OperatingModule) : rules.FindSound(id, context.OperatingModule, out problem);
            return named?.QualifiedId ?? throw new ScriptValueException($"{field}: {problem}");
        };
    }

    private static void SetSmoke(CampaignContext campaign, Definition area, JsonElement json, FlowNames names)
    {
        if (AreaFlows.Of(area)?.Smoke is null)
        {
            throw new ScriptValueException($"area '{area.QualifiedId}' has no \"flows.smoke\", so nothing can smoke there.");
        }

        FlowState state = StateOf(campaign.State);
        string id = json.GetProperty("id").GetString()!;
        SmokeEmitter? was = state.SmokeIn(area).FirstOrDefault(source => source.Id == id);
        NeedsPlace(area, id, was is not null, json);
        state.For(area).Smoke[id] = AreaFlows.SmokeOf(json, was, campaign.Campaign.Clock.ElapsedMs, names);
    }

    private static void SetWater(CampaignContext campaign, Definition area, JsonElement json, FlowNames names)
    {
        FlowState state = StateOf(campaign.State);
        NeedsWater(area);
        string id = json.GetProperty("id").GetString()!;
        WaterEmitter? was = state.WaterIn(area).FirstOrDefault(source => source.Id == id);
        NeedsPlace(area, id, was is not null, json);
        state.For(area).Water[id] = AreaFlows.WaterOf(json, was, campaign.Campaign.Clock.ElapsedMs, names);
    }

    private static void Puff(CampaignContext campaign, Definition area, JsonElement json)
    {
        if (AreaFlows.Of(area)?.Smoke is null)
        {
            throw new ScriptValueException($"area '{area.QualifiedId}' has no \"flows.smoke\", so nothing can smoke there.");
        }

        // A host only takes puffs where the party is. Smoke in the air is not kept for other areas either.
        if (campaign.Runner.HostFillsVoxels && campaign.Campaign.Area == area)
        {
            StateOf(campaign.State).For(area).Puffs.Add(new SmokeBurst(AreaFlows.BoxOf(json, null), json.GetProperty("smoke").GetDouble(), json.OptionalDouble("heat") ?? 0));
        }
    }

    private static void Pour(CampaignContext campaign, Definition area, JsonElement json)
    {
        NeedsWater(area);
        // Without a host no water runs anywhere, and pours would only pile up.
        if (campaign.Runner.HostFillsVoxels)
        {
            StateOf(campaign.State).For(area).Pours.Add(WaterPour.Of(json));
        }
    }

    private static void SetWind(CampaignContext campaign, Definition area, JsonElement json)
    {
        if (AreaFlows.Of(area) is null)
        {
            throw new ScriptValueException($"area '{area.QualifiedId}' has no \"flows\", so wind cannot be set on its flows.");
        }

        AreaFlowState state = StateOf(campaign.State).For(area);
        if (json.OptionalBoolean("reset") == true)
        {
            state.Wind = null;
            return;
        }

        if (!json.TryGetProperty("wind", out JsonElement windEl))
        {
            throw new ScriptValueException("set_wind requires \"wind\": [east, south, up] in m/s (or \"reset\": true).");
        }

        state.Wind = FlowBox.Point(windEl);
    }

    private static void ApplySetFlowsOp(CampaignContext campaign, Definition area, JsonElement json, FlowNames names)
    {
        if (AreaFlows.Of(area) is null)
        {
            throw new ScriptValueException($"area '{area.QualifiedId}' has no \"flows\", so set_flows cannot run there.");
        }

        Each("smoke", item => SetSmoke(campaign, area, item, names));
        Each("water", item => SetWater(campaign, area, item, names));
        Each("fire", item => Fires.Set(campaign, area, item, names));
        Each("puffs", item => Puff(campaign, area, item));
        Each("pours", item => Pour(campaign, area, item));
        Each("flares", item => Fires.Flare(campaign, area, item));
        Each("douses", item => Fires.Douse(campaign, area, item));
        Each("covers", item => Fires.Cover(campaign, area, item));
        if (json.OptionalBoolean("reset_wind") == true)
        {
            StateOf(campaign.State).For(area).Wind = null;
        }
        else if (json.TryGetProperty("wind", out JsonElement windEl))
        {
            StateOf(campaign.State).For(area).Wind = FlowBox.Point(windEl);
        }

        void Each(string list, Action<JsonElement> apply)
        {
            if (json.TryGetProperty(list, out JsonElement items))
            {
                for (int i = 0; i < items.GetArrayLength(); i++)
                {
                    apply(items[i]);
                }
            }
        }
    }

    private static void NeedsWater(Definition area)
    {
        if (AreaFlows.Of(area)?.Water is null)
        {
            throw new ScriptValueException($"area '{area.QualifiedId}' has no \"flows.water\", so nothing can be wet there.");
        }
    }

    internal static void NeedsPlace(Definition area, string id, bool known, JsonElement json)
    {
        if (!known && !json.TryGetProperty("pos", out _))
        {
            throw new ScriptValueException($"'{id}' is new in area '{area.QualifiedId}', so it needs \"pos\".");
        }
    }

    private static IDefinition? RunSetFlows(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition flows = (Definition)evt;
        Definition area = flows.Json.TryGetProperty("area", out _) ? campaign.Rules.Reference(flows, "$.area") : campaign.Campaign.Area;
        try
        {
            Each("smoke", (json, names) => SetSmoke(campaign, area, json, names));
            Each("water", (json, names) => SetWater(campaign, area, json, names));
            Each("fire", (json, names) => Fires.Set(campaign, area, json, names));
            Each("puffs", (json, _) => Puff(campaign, area, json));
            Each("pours", (json, _) => Pour(campaign, area, json));
            Each("flares", (json, _) => Fires.Flare(campaign, area, json));
            Each("douses", (json, _) => Fires.Douse(campaign, area, json));
            Each("covers", (json, _) => Fires.Cover(campaign, area, json));
            if (flows.Json.TryGetProperty("wind", out JsonElement windEl))
            {
                if (AreaFlows.Of(area) is null)
                {
                    throw new ScriptValueException($"area '{area.QualifiedId}' has no \"flows\", so wind cannot be set on its flows.");
                }

                StateOf(campaign.State).For(area).Wind = FlowBox.Point(windEl);
            }
        }
        catch (ScriptValueException problem)
        {
            context.Emit(new RefusedFact(problem.Message));
        }

        if (flows.Json.OptionalText("text") is { Length: > 0 } text)
        {
            context.Emit(new TextFact(text));
        }

        return campaign.Next(flows, "$.next");

        void Each(string list, Action<JsonElement, FlowNames> apply)
        {
            for (int i = 0; flows.Json.TryGetProperty(list, out JsonElement items) && i < items.GetArrayLength(); i++)
            {
                string at = $"$.{list}[{i}]";
                apply(items[i], (field, _) => campaign.Rules.Reference(flows, $"{at}.{field}").QualifiedId);
            }
        }
    }

    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (Definition area in definitions.OfType(DefinitionTypes.Area.Name).Cast<Definition>())
        {
            if (!area.Json.TryGetProperty(FieldName, out JsonElement flows))
            {
                continue;
            }

            void Problem(string path, string message)
            {
                (string module, string file, string jsonPath) = area.DiagnosticLocation(path);
                report(new ModuleDiagnostic(Rule, message, module, file, jsonPath));
            }

            if (area.Json.OptionalText("renderer") != VoxelDomain.Kind)
            {
                Problem("$.flows", "Smoke, water, fire and blasts run through voxels, so an area with \"flows\" has \"renderer\": \"voxels\".");
            }

            foreach (string kind in (string[])["smoke", "water", "fire"])
            {
                if (!flows.TryGetProperty(kind, out JsonElement block))
                {
                    continue;
                }

                if (block.OptionalText("color") is string color && !IsColor(color))
                {
                    Problem($"$.flows.{kind}.color", $"'{color}' is not a colour; write #rgb or #rrggbb.");
                }

                CheckSources(block, $"$.flows.{kind}.sources", Problem);
            }

            if (flows.TryGetProperty("smoke", out JsonElement smoke) && smoke.OptionalDouble("sight_threshold") is < 0 or > 1)
            {
                Problem("$.flows.smoke.sight_threshold", "sight_threshold is a share of light, from 0 (smoke hides nothing) to 1.");
            }

            if (flows.TryGetProperty("smoke", out smoke) && smoke.OptionalDouble("settles") is <= 0)
            {
                Problem("$.flows.smoke.settles", "settles is a time in seconds, above 0.");
            }

            if (flows.TryGetProperty("water", out JsonElement water) && water.TryGetProperty("fills", out JsonElement fills))
            {
                for (int i = 0; i < fills.GetArrayLength(); i++)
                {
                    FlowBox box = FlowBox.Between(fills[i].GetProperty("min"), fills[i].GetProperty("max"));
                    if (Math.Min(box.Width, Math.Min(box.Depth, box.Height)) <= 0)
                    {
                        Problem($"$.flows.water.fills[{i}]", "A box's \"min\" is less than its \"max\" on every axis [x, y, z].");
                    }
                }
            }

            Fires.Check(flows, Problem);
            Blows.Check(flows, Problem);
            if (flows.TryGetProperty("wading", out JsonElement wading))
            {
                if (wading.OptionalDouble("speed") is < 0 or > 1)
                {
                    Problem("$.flows.wading.speed", "speed is the share of their speed left in deep water, from 0 to 1.");
                }

                if (wading.OptionalDouble("carries") is < 0 or > 1)
                {
                    Problem("$.flows.wading.carries", "carries is the share of the water's speed that takes people along, from 0 (nobody) to 1.");
                }

                Drowning.Check(wading, Problem);
            }
        }
    }

    private static void CheckSources(JsonElement block, string path, Action<string, string> problem)
    {
        if (!block.TryGetProperty("sources", out JsonElement sources))
        {
            return;
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        for (int i = 0; i < sources.GetArrayLength(); i++)
        {
            string id = sources[i].GetProperty("id").GetString()!;
            if (!ids.Add(id))
            {
                problem($"{path}[{i}].id", $"Another source is called '{id}'. Setting one would change the other, so each has its own name.");
            }
        }
    }

    private static bool IsColor(string text) => text.Length is 4 or 7 && text[0] == '#' && text.Skip(1).All(char.IsAsciiHexDigit);

    private sealed class FlowsCommand : Command<IReadOnlyList<string>>
    {
        public override string Verb => "flows";

        public override IReadOnlyList<string> Syntax => ["flows"];

        public override string Description => "Lists what gives smoke, water and fire in the current area, and the air, water and heat where the party stands.";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words;
            return words.Count == 1;
        }

        public override void Run(DomainContext context, IReadOnlyList<string> words)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            Definition area = campaign.Campaign.Area;
            if (AreaFlows.Of(area) is null)
            {
                context.Emit(new TextFact("Nothing smokes, runs or burns in this area."));
                return;
            }

            FlowState state = StateOf(campaign.State);
            long now = campaign.Campaign.Clock.ElapsedMs;
            StringBuilder text = new();
            foreach (SmokeEmitter source in state.SmokeIn(area))
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"smoke {source.Id} at {Place(source.Box)}: {(source.RunsAt(now) ? $"{source.Smoke:0.##} g/s, {source.Heat:0.#} kW" : "out")}");
            }

            foreach (WaterEmitter source in state.WaterIn(area))
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"water {source.Id} at {Place(source.Box)}: {(source.RunsAt(now) ? $"{source.Rate:0.##} l/s" : "off")}");
            }

            foreach (FireEmitter source in state.FireIn(area))
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"fire {source.Id} at {Place(source.Box)}: {(source.RunsAt(now) ? $"{source.Heat:0.##} kW" : "out")}");
            }

            if (In(campaign.Runner, area) is IAreaFlows flows && Everyone(campaign.Runner, area).Select(one => (WorldPoint?)one.Feet).FirstOrDefault() is WorldPoint feet)
            {
                const double eyes = 1.5;
                AirAt air = flows.Air(feet with { Z = feet.Z + eyes });
                WaterAt water = flows.Water(feet with { Z = feet.Z + 0.05 });
                FlowSummary summary = flows.Summary();
                text.AppendLine(CultureInfo.InvariantCulture, $"here: smoke {air.Smoke:0.###} g/m3, {air.Warmth:0.#} K over outside, water {water.Depth:0.##} deep and running {Math.Sqrt((water.FlowX * water.FlowX) + (water.FlowY * water.FlowY)):0.##} a second, fire {flows.Fire(feet with { Z = feet.Z + ChestHeight }).Heat:0.#} kW/m2");
                text.AppendLine(CultureInfo.InvariantCulture, $"area: {summary.BurningVoxels} burning ({summary.BurningKilowatts:0.#} kW, {summary.Hearths.Count} hearths), smoke {summary.SmokeGrams:0.##} g, water {summary.WaterCubicMetres:0.##} m3 ({summary.WaterMovingCells} moving)");
            }
            else
            {
                text.AppendLine("here: clear and dry (this game runs no smoke, water or fire)");
            }

            if (Drowning.Left(campaign, GridWorld.Party) is decimal breath)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"air for {breath:0.#} s under water");
            }

            context.Emit(new TextFact(text.ToString().TrimEnd()));
        }

        private static string Place(FlowBox box) => string.Create(CultureInfo.InvariantCulture, $"({box.X:0.##}, {box.Y:0.##}, {box.Z:0.##})");
    }
}
