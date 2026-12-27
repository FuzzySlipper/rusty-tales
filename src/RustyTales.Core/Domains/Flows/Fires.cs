using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using static RustyTales.Core.Domains.Flows.FlowFields;
using static RustyTales.Core.Domains.Flows.FlowsDomain;

namespace RustyTales.Core.Domains.Flows;

/// <summary>
/// Fire in an area's flows: what burns there from the start, what play lights and puts out, and how it hurts. What catches, how long it
/// burns and what it leaves is told by the surfaces the voxels wear (<see cref="SurfaceMatter"/>).
/// </summary>
internal static class Fires
{
    /// <summary>The boxes of voxels that burned, in a save.</summary>
    internal static ListKind SavedBurningKind { get; } = new(new IntegerKind(), 6);

    /// <summary>A fire source in a save.</summary>
    internal static ObjectKind SavedKind { get; } = new([.. Fields(placed: true), SizeField, UntilField]);

    internal static ObjectKind FlareKind { get; } = new(
    [
        .. Box,
        new("heat", new NumberKind(), false, $"Kilojoules in the flames that fill the box and are gone at once, most of which warm the room. Defaults to {FireBurst.DefaultHeat.ToString(CultureInfo.InvariantCulture)} for each cubic unit of it."),
        new("seconds", new NumberKind(), false, $"How long it burns on, on whatever is solid in the box with air over it. Defaults to {FireBurst.DefaultSeconds.ToString(CultureInfo.InvariantCulture)}, which lights boards; 0 leaves nothing burning on stone."),
    ]);

    internal static ObjectKind DouseKind { get; } = new(
    [
        .. Box,
        new("litres", new NumberKind(), true, "How much water falls on it: 2 for each square unit put out burning boards."),
    ]);

    internal static ObjectKind CoverKind { get; } = new(
    [
        .. Box,
        new("seconds", new NumberKind(), false, $"How long the spilled fuel burns once lit. Defaults to {FuelCover.DefaultSeconds.ToString(CultureInfo.InvariantCulture)}."),
    ]);

    /// <summary>The <c>fire</c> block of an area's flows.</summary>
    internal static Field Block { get; } = new(
        "fire",
        new ObjectKind(
        [
            new("hurts", new ObjectKind(
            [
                new("from", new NumberKind(), false, $"The heat it hurts from, in kilowatts a square metre: 1 is a hot sun, 2.5 is borne for half a minute, 20 is in the flames. Defaults to {AreaFlows.DefaultFireHurts.ToString(CultureInfo.InvariantCulture)}."),
                new("every", new NumberKind(), false, $"Seconds from one time it hurts them to the next. Defaults to {AreaFlows.DefaultFireEvery.ToString(CultureInfo.InvariantCulture)}."),
                new("operations", new ListKind(new OperationKind(TacticsTargeting.Reads, TacticsTargeting.Operations)), true, "Operations run on everyone who stands in that heat, each time."),
            ]), false, "What it does to whoever stands in its heat, the party and its foes alike. Without it, fire hurts nobody."),
            new("sources", new ListKind(new ObjectKind(Fields(placed: true))), false, "What keeps burning there from the start, and lights what it touches."),
            new("covers", new ListKind(CoverKind), false, "Unlit fuel spills (oil/accelerant) lying on solid surfaces from the start; they stay inert until flame or heat ignites them."),
            FlowSound.Field("sound", "A loop heard wherever something burns there, and the louder the harder it burns: a crate crackles, a room roars. Its volume is that of a room on fire."),
            FlowSound.Field("steam_sound", "A loop heard where water or rain boils off hot surfaces and flames into steam, the louder the more steam rises."),
        ]),
        false,
        "Fire. Present, even empty, when anything in the area may burn: the surfaces of its surface_set with \"burns\" do. Its smoke shows with flows.smoke, and flows.water puts it out.");

    /// <summary>The fields of a fire source, which is a flame at a point.</summary>
    internal static Field[] Fields(bool placed) =>
    [
        .. Placed(placed).Where(field => field != SizeField),
        new("heat", new NumberKind(), false, $"Kilowatts it gives: a torch {FireEmitter.TorchHeat.ToString(CultureInfo.InvariantCulture)} (the default), a cutting torch 25. What it touches catches the sooner."),
        FxField,
        SoundField,
        On("Whether it burns."),
    ];

    internal static DefinitionType SetOp { get; } = new(
        "set_fire",
        "Lights, changes or puts out something that keeps burning in an area with flows.fire: a torch, a brazier, a gas jet. It lights what burns next to it. Fields left out stay as they were, except that it is on again unless \"on\" is false, and only \"seconds\" given here stops it. Saved with the game.",
        [.. Fields(placed: false), SecondsField, AreaField],
        """{ "op": "set_fire", "id": "gas_jet", "pos": [12.5, 8.1, 0.6], "heat": 20, "seconds": 30 }""");

    internal static DefinitionType FlareOp { get; } = new(
        "flare",
        "Fills a box with flames for a moment, which light what burns in it: a burst of a flamethrower, a spell, spilled fuel. In an area where the party is not it does nothing.",
        [.. FlareKind.Fields, AreaField],
        """{ "op": "flare", "pos": [6.5, 4.5, 0.5], "size": [1, 1, 1] }""");

    internal static DefinitionType DouseOp { get; } = new(
        "douse",
        "Puts out what burns in a box with water: a bucket, an extinguisher. In an area with flows.water the water then runs on; one without fire only gets wet. In an area where the party is not it does nothing.",
        [.. DouseKind.Fields, AreaField],
        """{ "op": "douse", "pos": [6.5, 4.5, 0.5], "size": [2, 2, 2], "litres": 40 }""");

    internal static DefinitionType SpillFuelOp { get; } = new(
        "spill_fuel",
        "Spills unlit flammable fuel (oil/accelerant) onto solid voxels in a box without igniting it. It stays inert until a flame, torch, flare, or spreading fire reaches it, then flashes up rapidly. Saved with the game.",
        [.. CoverKind.Fields, AreaField],
        """{ "op": "spill_fuel", "pos": [6.5, 4.5, 0.2], "size": [1.5, 1.5, 0.5], "seconds": 12 }""");

    internal static void Register(DomainRegistration domain)
    {
        domain.ScriptOperation(new ScriptOperation(SetOp, (context, json) => Set(CampaignContext.Of(context), AreaOf(context, json), json, NamesOf(context))));
        domain.ScriptOperation(new ScriptOperation(FlareOp, (context, json) => Flare(CampaignContext.Of(context), AreaOf(context, json), json)));
        domain.ScriptOperation(new ScriptOperation(DouseOp, (context, json) => Douse(CampaignContext.Of(context), AreaOf(context, json), json)));
        domain.ScriptOperation(new ScriptOperation(SpillFuelOp, (context, json) => Cover(CampaignContext.Of(context), AreaOf(context, json), json)));
        domain.ClockStep(new ClockStep(ClockPhase.Events, "flows.fire", (context, tick) => Burn(CampaignContext.Of(context), tick)));
    }

    /// <summary>Reports what is wrong with the fire of an area's <paramref name="flows"/>.</summary>
    internal static void Check(JsonElement flows, Action<string, string> problem)
    {
        if (!flows.TryGetProperty("fire", out JsonElement fire))
        {
            return;
        }

        if (fire.TryGetProperty("hurts", out JsonElement hurts))
        {
            foreach (string field in (string[])["from", "every"])
            {
                if (hurts.OptionalDouble(field) is <= 0)
                {
                    problem($"$.flows.fire.hurts.{field}", $"{field} is above 0.");
                }
            }
        }

        if (fire.TryGetProperty("covers", out JsonElement covers))
        {
            for (int i = 0; i < covers.GetArrayLength(); i++)
            {
                if (covers[i].OptionalDouble("seconds") is <= 0)
                {
                    problem($"$.flows.fire.covers[{i}].seconds", "seconds is above 0.");
                }
            }
        }
    }

    internal static void Set(CampaignContext campaign, Definition area, JsonElement json, FlowNames names)
    {
        NeedsFire(area);
        FlowState state = StateOf(campaign.State);
        string id = json.GetProperty("id").GetString()!;
        FireEmitter? was = state.FireIn(area).FirstOrDefault(source => source.Id == id);
        NeedsPlace(area, id, was is not null, json);
        state.For(area).Fire[id] = AreaFlows.FireOf(json, was, campaign.Campaign.Clock.ElapsedMs, names);
    }

    internal static void Flare(CampaignContext campaign, Definition area, JsonElement json)
    {
        NeedsFire(area);
        if (HostRuns(campaign, area))
        {
            FlowBox box = AreaFlows.BoxOf(json, null);
            StateOf(campaign.State).For(area).Flares.Add(new FireBurst(box, json.OptionalDouble("heat") ?? FireBurst.DefaultHeat * box.Width * box.Depth * box.Height, json.OptionalDouble("seconds") ?? FireBurst.DefaultSeconds, SeedOf(campaign)));
        }
    }

    internal static void Cover(CampaignContext campaign, Definition area, JsonElement json)
    {
        NeedsFire(area);
        FuelCover cover = FuelCover.Of(json);
        if (cover.Seconds <= 0)
        {
            throw new ScriptValueException("spill_fuel $.seconds must be above 0.");
        }

        AreaFlowState state = StateOf(campaign.State).For(area);
        state.Covers.Add(cover);
    }

    internal static void Douse(CampaignContext campaign, Definition area, JsonElement json)
    {
        AreaFlows? flows = AreaFlows.Of(area);
        if (flows is not { Fire: not null } and not { Water: not null })
        {
            throw new ScriptValueException($"area '{area.QualifiedId}' has neither \"flows.fire\" nor \"flows.water\", so there is nothing to douse.");
        }

        if (!HostRuns(campaign, area))
        {
            return;
        }

        AreaFlowState state = StateOf(campaign.State).For(area);
        WaterPour water = WaterPour.Of(json);
        if (flows.Fire is not null)
        {
            state.Douses.Add(water);
        }

        if (flows.Water is not null)
        {
            state.Pours.Add(water);
        }
    }

    /// <summary>Whether a host takes what is let loose at once in <paramref name="area"/>: only where the party is.</summary>
    private static bool HostRuns(CampaignContext campaign, Definition area) => campaign.Runner.HostFillsVoxels && campaign.Campaign.Area == area;

    private static void NeedsFire(Definition area)
    {
        if (AreaFlows.Of(area)?.Fire is null)
        {
            throw new ScriptValueException($"area '{area.QualifiedId}' has no \"flows.fire\", so nothing can burn there.");
        }
    }

    /// <summary>Hurts whoever stands in the heat of a fire, when the step is one in which it does.</summary>
    private static void Burn(CampaignContext campaign, ClockTick tick)
    {
        Definition area = campaign.Campaign.Area;
        if (AreaFlows.Of(area)?.Fire is not FireRules rules || !rules.FallsDueIn(tick.EndMs, tick.StepMs) || In(campaign.Runner, area) is not IAreaFlows flows)
        {
            return;
        }

        List<(string Id, WorldPoint Feet)> hot = [.. Everyone(campaign.Runner, area).Where(one => flows.Fire(one.Feet with { Z = one.Feet.Z + ChestHeight }).Heat >= rules.From)];
        foreach ((string who, _) in InTurn(campaign, area, hot))
        {
            OperateOn(campaign, who, area, FireRules.OperationsPath);
        }
    }

    /// <summary>Runs operations on everyone who still stands among <paramref name="occupant"/>: a body's members, the party or a character.</summary>
    internal static void OperateOn(CampaignContext campaign, string occupant, Definition owner, string path)
    {
        if (campaign.World() is TacticalWorld world && world.Holds(occupant))
        {
            world.OperateOn(occupant, owner, path);
            return;
        }

        bool fell = false;
        foreach (Characters.Character member in WithoutBody(campaign, occupant))
        {
            fell |= campaign.RunOperations(owner, path, member, null);
        }

        AfterFalls(campaign, fell);
    }

    /// <summary>Those among <paramref name="occupant"/> who still stand, in an area without a fight.</summary>
    internal static List<Characters.Character> WithoutBody(CampaignContext campaign, string occupant)
    {
        IEnumerable<Characters.Character> all = occupant == GridWorld.Party
            ? campaign.Campaign.Party
            : campaign.Campaign.Characters.AllCharacters.Find(occupant) is Characters.Character one ? [one] : [];
        return [.. all.Where(member => !Combat.DefeatedRule.Holds(campaign.Rules, member))];
    }

    internal static void AfterFalls(CampaignContext campaign, bool fell)
    {
        if (fell)
        {
            campaign.Runner.PartyStatus.CheckNonCombatPartyDefeat(campaign.Dice, campaign.FactSink);
        }
    }
}
