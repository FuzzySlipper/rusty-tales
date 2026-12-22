using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// What a character that goes about by itself has done so far: what it is doing, which part of its schedule it is in
/// and what it remembers. How it behaves is in its definition's <c>behavior</c>; where it stands is its position.
/// </summary>
public sealed class CharacterBehavior
{
    /// <summary>The name of what it is doing now, from <c>initial_state</c> until something sets it.</summary>
    public string State { get; set; } = BehaviorCapability.DefaultState;

    /// <summary>The sprite it has been given in place of its own, or null.</summary>
    public string? Sprite { get; set; }

    /// <summary>Whether it has been told to let others walk through where it stands, or null while its definition says.</summary>
    public bool? Passable { get; set; }

    /// <summary>It takes one turn in this many.</summary>
    public int ActsEveryTurns { get; set; } = 1;

    /// <summary>Turns until it next acts, or null when it hasn't started counting.</summary>
    public int? TurnsUntilAct { get; set; }

    /// <summary>The waypoint it is making for.</summary>
    public int Waypoint { get; set; }

    /// <summary>The cell of its schedule it has settled at, or null while it walks there.</summary>
    public (int X, int Y)? Station { get; set; }

    /// <summary>
    /// The part of its schedule its position belongs to, <see cref="NoSlot"/> when none was running, or null while it
    /// has only ever stood where its schedule says. <see cref="Away"/> when it fell while its schedule had it on no map.
    /// </summary>
    public int? Slot { get; set; }

    /// <summary>Whether something placed it where it is, which holds until its schedule moves on.</summary>
    public bool Held { get; set; }

    /// <summary>ID of the character it was told to follow, "" when it was told to follow nobody, or null while that is up to whom it is bound to.</summary>
    public string? Follows { get; set; }

    /// <summary>What it remembers, by name.</summary>
    public SortedDictionary<string, Value> Memory { get; } = new(StringComparer.Ordinal);

    /// <summary>The <see cref="Slot"/> of a time its schedule says nothing about.</summary>
    public const int NoSlot = -1;

    /// <summary>The <see cref="Slot"/> of someone last known to be on no map, whose position is only where they were before.</summary>
    public const int Away = -2;
}

/// <summary>How a character goes about by itself: its <c>behavior</c> block and <see cref="CharacterBehavior"/>.</summary>
public sealed class BehaviorCapability : CharacterCapability<CharacterBehavior>
{
    internal const string DefaultState = "default";

    private static readonly ListKind Cell = new(new IntegerKind(), 2);

    private static readonly ObjectKind Slot = new(
    [
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), true, "When this part of the schedule runs; the first whose when is true does."),
        new("present", new BooleanKind(), false, "false keeps it off the map for this part (default true)."),
        new("area", new ReferenceKind("area"), false, "The area it is in for this part, when that isn't the one it lives in. Give at or entry too."),
        new("entry", new TextKind(), false, "An entry of that area to stand at, instead of at."),
        new("at", Cell, false, "The cell [x, y] it goes to for this part."),
        new("movement", new EnumKind(["still", "wander", "patrol", "chase"]), false, "How it moves during this part."),
        new("radius", new IntegerKind(), false, "How far it wanders from its place, in cells."),
        new("waypoints", new ListKind(Cell), false, "The cells it patrols during this part, in order."),
        new("chase_range", new IntegerKind(), false, "How near the party must be for it to give chase, in cells."),
        new("chase_sight", new BooleanKind(), false, "true: it chases only while it can see the party."),
        new("sprite", new ReferenceKind("asset", "figure"), false, "The figure it is drawn with during this part, such as one asleep."),
        new("talk", new ReferenceKind("event"), false, "What talking to it runs during this part, instead of services.talk."),
        new("on_contact", new BooleanKind(), false, "true: it starts talking by itself when it ends a step beside the party or the party bumps into it."),
        new("awareness_radius", new IntegerKind(), false, "How far it notices things during this part, in cells; 0 when asleep."),
    ]);

    public override string Id => "behavior";

    public override int Version => 1;

    public override DefinitionType Shape { get; } = new(
        "behavior",
        "What it does by itself on a map: how it moves, its schedule, and what it notices. Without it, it stands where it was put.",
        [
            new("movement", new EnumKind(["still", "wander", "patrol", "chase", "follow", "script"]), false, "How it moves each turn: \"still\" (default; someone bound to a character follows them), \"follow\" (after whoever it is bound to or set_behavior names, into other areas too), \"wander\" (a random step, within radius if given), \"patrol\" (from waypoint to waypoint), \"chase\" (after the party, within chase_range) or \"script\" (only as the character.turn event decides)."),
            new("radius", new IntegerKind(), false, "How far it wanders from its place, in cells; without it, anywhere."),
            new("waypoints", new ListKind(Cell), false, "The cells [[x, y], ...] it patrols, in order."),
            new("chase_range", new IntegerKind(), false, "How near the party must be for it to give chase, in cells; without it, any distance."),
            new("chase_sight", new BooleanKind(), false, "true: it chases only while it can see the party."),
            new("on_contact", new BooleanKind(), false, "true: it starts talking by itself when it ends a step beside the party or the party bumps into it."),
            new("passable", new BooleanKind(), false, "true: others walk through the cell it stands in, like someone who has stepped aside, and can still talk to it (default false). set_behavior changes it."),
            new("acts_every_turns", new IntegerKind(), false, "It takes one turn in this many (default 1)."),
            new("initial_state", new TextKind(), false, "The name of what it is doing at the start (default \"default\"). character.turn and expressions read it, and set_behavior changes it."),
            new("state_sprites", new MapKind(new TextKind(), new ReferenceKind("asset", "figure")), false, "The figure it is drawn with in each state, by the state's name, instead of look.sprite."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "It is on the map only while this is true."),
            new("schedule", new ListKind(Slot), false, "Where it is and what it does at different times: the first part whose when is true runs. It walks to a new place in the same area while the party is there, and is simply there otherwise."),
            new("body", new ReferenceKind("body"), false, "The body it has in a tactical area while it stands there by itself: how it moves, what it can do and how it falls (see `tales schema body`). Without one it takes the area's tactics people.body, or just stands there."),
            new("tactics", new ReferenceKind("tactical_behavior"), false, "The tactical_behavior its body runs there, such as one that fights back. Its days (movement, schedule) go on while that behavior patrols, and all the time without one."),
            new("awareness_radius", new IntegerKind(), false, "How far it notices what happens, in cells (default 8; 0 never)."),
            new("on_witness", new ReferenceKind("event"), false, "Runs when it sees an offence itself (an observe event, a theft, or an owned door forced)."),
        ],
        """{ "movement": "wander", "radius": 2, "schedule": [ { "when": "campaign.hour >= 20", "at": [9, 4], "movement": "still", "awareness_radius": 0 } ] }""");

    public override ScriptRecord ScriptView { get; } = new(
        "BehaviorInfo",
        "What a character is doing by itself.",
        [
            new("state", ExprType.Text, "The name of what it is doing, \"default\" until something sets it."),
            new("acts_every_turns", ExprType.Number, "It takes one turn in this many."),
            new("turns_until_act", ExprType.Number, "Turns until it next acts."),
        ]);

    /// <summary>What <paramref name="character"/> has done so far, to read; nothing is kept for one that hasn't done anything.</summary>
    internal static CharacterBehavior Of(Character character) => character.Capabilities.Find(ActorsDomain.Behavior) ?? new CharacterBehavior();

    /// <summary>What <paramref name="character"/> has done so far, to change.</summary>
    internal static CharacterBehavior For(Character character)
    {
        if (character.Capabilities.Find(ActorsDomain.Behavior) is not CharacterBehavior state)
        {
            state = new CharacterBehavior();
            character.Capabilities.Set(ActorsDomain.Behavior, state);
        }

        return state;
    }

    public override void CheckDefinition(IDefinition definition, JsonElement block, Action<string, string> report)
    {
        string movement = block.TryGetProperty("movement", out JsonElement own) ? own.GetString()! : "still";
        bool waypoints = CheckMovement(block, "$", movement, hasWaypoints: false, report);
        if (block.TryGetProperty("acts_every_turns", out JsonElement cadence) && cadence.GetInt32() < 1)
        {
            report("$.acts_every_turns", "acts_every_turns must be at least 1.");
        }

        if (block.TryGetProperty("initial_state", out JsonElement state) && string.IsNullOrWhiteSpace(state.GetString()))
        {
            report("$.initial_state", "A state needs a name.");
        }

        if (!block.TryGetProperty("schedule", out JsonElement schedule))
        {
            return;
        }

        for (int index = 0; index < schedule.GetArrayLength(); index++)
        {
            JsonElement slot = schedule[index];
            string path = $"$.schedule[{index}]";
            CheckMovement(slot, path, slot.TryGetProperty("movement", out JsonElement during) ? during.GetString()! : movement, waypoints, report);
            bool elsewhere = slot.TryGetProperty("area", out _);
            if (slot.TryGetProperty("entry", out _) && !elsewhere)
            {
                report($"{path}.entry", "entry names an entry of the area this part gives, and it gives none.");
            }
        }
    }

    /// <summary>Checks the movement fields of the block or one part of its schedule; whether it gives waypoints.</summary>
    private static bool CheckMovement(JsonElement json, string path, string movement, bool hasWaypoints, Action<string, string> report)
    {
        if (json.TryGetProperty("radius", out JsonElement radius) && radius.GetInt32() < 0)
        {
            report($"{path}.radius", "radius must be at least 0.");
        }

        if (json.TryGetProperty("chase_range", out JsonElement range) && range.GetInt32() < 1)
        {
            report($"{path}.chase_range", "chase_range must be at least 1.");
        }

        bool own = json.TryGetProperty("waypoints", out JsonElement waypoints);
        if (own && waypoints.GetArrayLength() == 0)
        {
            report($"{path}.waypoints", "waypoints needs at least one cell.");
        }
        else if (movement == "patrol" && !own && !hasWaypoints)
        {
            report($"{path}.waypoints", "movement \"patrol\" needs at least one cell in \"waypoints\".");
        }

        return own;
    }

    public override CharacterBehavior Create(IDefinition definition, JsonElement block, IDefinitionLookup definitions, DiceRoller dice) => new()
    {
        State = block.TryGetProperty("initial_state", out JsonElement state) ? state.GetString()! : DefaultState,
        ActsEveryTurns = block.TryGetProperty("acts_every_turns", out JsonElement cadence) ? cadence.GetInt32() : 1,
    };

    public override void Write(Utf8JsonWriter writer, CharacterBehavior state)
    {
        if (state.State != DefaultState)
        {
            writer.WriteString("state", state.State);
        }

        if (state.Sprite is not null)
        {
            writer.WriteString("sprite", state.Sprite);
        }

        if (state.Passable is bool passable)
        {
            writer.WriteBoolean("passable", passable);
        }

        if (state.ActsEveryTurns != 1)
        {
            writer.WriteNumber("acts_every_turns", state.ActsEveryTurns);
        }

        if (state.TurnsUntilAct is int turns)
        {
            writer.WriteNumber("turns_until_act", turns);
        }

        if (state.Waypoint != 0)
        {
            writer.WriteNumber("waypoint", state.Waypoint);
        }

        if (state.Station is (int x, int y))
        {
            writer.WriteStartArray("station");
            writer.WriteNumberValue(x);
            writer.WriteNumberValue(y);
            writer.WriteEndArray();
        }

        if (state.Slot is int slot)
        {
            writer.WriteNumber("slot", slot);
        }

        if (state.Held)
        {
            writer.WriteBoolean("held", true);
        }

        if (state.Follows is not null)
        {
            writer.WriteString("follows", state.Follows);
        }

        if (state.Memory.Count > 0)
        {
            writer.WriteStartObject("memory");
            WriteMemory(writer, state.Memory);
            writer.WriteEndObject();
        }
    }

    private static readonly ObjectKind Saved = new(
    [
        new("state", new TextKind(), false, ""),
        new("sprite", new TextKind(), false, ""),
        new("passable", new BooleanKind(), false, ""),
        new("acts_every_turns", new IntegerKind(), false, ""),
        new("turns_until_act", new IntegerKind(), false, ""),
        new("waypoint", new IntegerKind(), false, ""),
        new("station", Cell, false, ""),
        new("slot", new IntegerKind(), false, ""),
        new("held", new BooleanKind(), false, ""),
        new("follows", new TextKind(), false, ""),
        new("memory", new JsonObjectKind(), false, ""),
    ]);

    public override CharacterBehavior Read(JsonElement json, IDefinitionLookup definitions, Action<string, string> error, Action<string, string> dropped)
    {
        CharacterBehavior state = new();
        if (Saved.ShapeError(json, "$") is string problem)
        {
            error("$", problem);
            return state;
        }

        state.State = json.TryGetProperty("state", out JsonElement name) ? name.GetString()! : DefaultState;
        state.Sprite = json.TryGetProperty("sprite", out JsonElement sprite) ? sprite.GetString() : null;
        state.Passable = json.OptionalBoolean("passable");
        state.ActsEveryTurns = Math.Max(1, Whole("acts_every_turns") ?? 1);
        state.TurnsUntilAct = Whole("turns_until_act");
        state.Waypoint = Math.Max(0, Whole("waypoint") ?? 0);
        state.Station = json.TryGetProperty("station", out JsonElement station) ? (station[0].GetInt32(), station[1].GetInt32()) : null;
        state.Slot = Whole("slot");
        state.Held = json.TryGetProperty("held", out JsonElement held) && held.GetBoolean();
        state.Follows = json.OptionalText("follows");
        if (json.TryGetProperty("memory", out JsonElement memory))
        {
            ReadMemory(memory, state.Memory);
        }

        return state;

        int? Whole(string field) => json.TryGetProperty(field, out JsonElement value) ? value.GetInt32() : null;
    }

    internal static void WriteMemory(Utf8JsonWriter writer, IReadOnlyDictionary<string, Value> memory)
    {
        foreach ((string key, Value value) in memory)
        {
            switch (value.Type)
            {
                case ExprType.Number:
                    writer.WriteNumber(key, value.Number);
                    break;
                case ExprType.Boolean:
                    writer.WriteBoolean(key, value.Boolean);
                    break;
                default:
                    writer.WriteString(key, value.Text);
                    break;
            }
        }
    }

    internal static void ReadMemory(JsonElement json, IDictionary<string, Value> memory)
    {
        foreach (JsonProperty entry in json.EnumerateObject())
        {
            Value? value = entry.Value.ValueKind switch
            {
                JsonValueKind.Number => Value.Of(entry.Value.GetDecimal()),
                JsonValueKind.True => Value.Of(true),
                JsonValueKind.False => Value.Of(false),
                JsonValueKind.String => Value.Of(entry.Value.GetString()!),
                _ => null,
            };
            if (value is Value known)
            {
                memory[entry.Name] = known;
            }
        }
    }

    public override CharacterBehavior Copy(CharacterBehavior state)
    {
        CharacterBehavior copy = new()
        {
            State = state.State,
            Sprite = state.Sprite,
            Passable = state.Passable,
            ActsEveryTurns = state.ActsEveryTurns,
            TurnsUntilAct = state.TurnsUntilAct,
            Waypoint = state.Waypoint,
            Station = state.Station,
            Slot = state.Slot,
            Held = state.Held,
            Follows = state.Follows,
        };
        foreach ((string key, Value value) in state.Memory)
        {
            copy.Memory[key] = value;
        }

        return copy;
    }

    public override ScriptArg ViewField(CharacterBehavior state, string field) => field switch
    {
        "state" => ScriptArg.Of(state.State),
        "acts_every_turns" => ScriptArg.Of(state.ActsEveryTurns),
        _ => ScriptArg.Of(state.TurnsUntilAct ?? state.ActsEveryTurns),
    };
}
