using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>A body's motion in progress: it still stands at its source cell, and holds <see cref="Slots"/> in the destination until it commits.</summary>
/// <param name="Kind"><c>step</c>, <c>dodge</c> or <c>turn</c>.</param>
public sealed record BodyMotion(string Kind, int X, int Y, Facing Facing, IReadOnlyList<string> Slots, long StartMs, long EndMs);

/// <summary>
/// An action in progress: which phase it is in since when, and the length of
/// each of its four phases (windup, commit, effect, recovery), worked out when
/// it started.
/// </summary>
/// <param name="Item">The item copy it uses, or null.</param>
/// <param name="FollowUp">Whether the actor started it on its own after another action.</param>
/// <param name="Order">The order of a round of simultaneous turns it carries out, when that named a target or a fallback. It holds until the action lands, however many rounds that takes.</param>
public sealed record RunningAction(
    string Action,
    int Phase,
    long PhaseStartMs,
    IReadOnlyList<long> Durations,
    ItemBinding? Item,
    bool FollowUp,
    string? Target = null,
    bool Holding = false,
    long FullChargeMs = 0,
    long MaxHoldMs = 0,
    decimal Charge = 0m,
    long HeldMs = 0,
    RoundOrder? Order = null)
{
    public string PhaseName => TacticsActionTypes.Phases[Phase];

    public long PhaseEndMs => Holding && Phase == 0
        ? (MaxHoldMs > 0 ? PhaseStartMs + MaxHoldMs : long.MaxValue)
        : PhaseStartMs + Durations[Phase];

    /// <summary>When the whole action ends, if nothing cuts it short.</summary>
    public long EndMs => Holding && Phase == 0
        ? (MaxHoldMs > 0 ? PhaseStartMs + MaxHoldMs + Durations.Skip(1).Sum() : long.MaxValue)
        : PhaseStartMs + Durations.Skip(Phase).Sum();
}

/// <summary>
/// The item copy a running action uses, wherever it moves in its holder's equipment.
/// Once it leaves the equipment (unequipped, replaced, handed over) the binding is
/// gone for good, even if the copy comes back, so play after loading a save taken in
/// between matches play straight through. A save records the copy's slot (-1 when
/// gone); loading binds the copy in that slot again (<see cref="TacticsDomain.BindItems"/>).
/// </summary>
public sealed class ItemBinding
{
    private ItemBinding(Characters.Character? holder, object? copy, int savedSlot)
    {
        Holder = holder;
        Copy = copy;
        SavedSlot = savedSlot;
    }

    /// <summary>The party member holding it, once bound.</summary>
    public Characters.Character? Holder { get; private set; }

    private object? Copy { get; set; }

    /// <summary>The slot a save recorded, until the copy is bound; -1 when it was already gone.</summary>
    public int SavedSlot { get; private set; }

    /// <summary>Binds the copy in <paramref name="holder"/>'s equipment slot <paramref name="slot"/>.</summary>
    public static ItemBinding To(Characters.Character holder, int slot)
    {
        object copy = holder.Equipment.CopyAt(slot).Identity;
        holder.Equipment.Watch(copy);
        return new ItemBinding(holder, copy, slot);
    }

    /// <summary>A binding read from a save, bound when play resumes.</summary>
    public static ItemBinding Saved(int slot) => new(null, null, slot);

    /// <summary>The copy's equipment slot now, or -1 once it has left the equipment (or was never bound again).</summary>
    public int Slot
    {
        get
        {
            if (Holder is null || Copy is null || Holder.Equipment.Left(Copy))
            {
                return -1;
            }

            IReadOnlyList<Characters.ItemCopy> copies = Holder.Equipment.Copies;
            for (int index = 0; index < copies.Count; index++)
            {
                if (ReferenceEquals(copies[index].Identity, Copy))
                {
                    return index;
                }
            }

            return -1;
        }
    }

    /// <summary>The slot to save: where the copy is now, or the saved one when it was never bound.</summary>
    internal int SlotToSave => Holder is null ? SavedSlot : Slot;

    /// <summary>The live item copy currently bound in its holder's equipment, or null when unbound/gone.</summary>
    internal Characters.ItemCopy? CurrentCopy => Slot is >= 0 and int slot && Holder is not null ? Holder.Equipment.CopyAt(slot) : null;

    /// <summary>Binds a saved binding to the copy now in its slot of <paramref name="holder"/>'s equipment, if there is one.</summary>
    internal void Bind(Characters.Character? holder)
    {
        if (holder is not null && SavedSlot >= 0 && SavedSlot < holder.Equipment.Count)
        {
            Holder = holder;
            Copy = holder.Equipment.CopyAt(SavedSlot).Identity;
            holder.Equipment.Watch(Copy);
        }

        SavedSlot = -1;
    }
}

/// <summary>One actor's timeline: a party member of the party body, or a body acting as itself.</summary>
public sealed class ActorState
{
    public RunningAction? Action { get; set; }

    /// <summary>When each action (qualified ID) may start again, from its cooldown_ms.</summary>
    public SortedDictionary<string, long> Cooldowns { get; } = new(StringComparer.Ordinal);

    /// <summary>When the actor may start any action, from an action's actor_cooldown_ms.</summary>
    public long ReadyMs { get; set; }

    /// <summary>Game-clock millisecond when this actor last took damage (transient UI telemetry for hit-recoil pulses).</summary>
    public long? LastHitMs { get; set; }

    /// <summary>Whether there is nothing to save: no action and no cooldown (the action clock step drops cooldowns once they pass).</summary>
    public bool IsIdle => Action is null && ReadyMs == 0 && Cooldowns.Count == 0;
}

/// <summary>One body's runtime state in an area: the part of the tactics domain that changes in play.</summary>
public sealed class TacticalBody(string id)
{
    public string Id { get; } = id;

    /// <summary>
    /// Whether this is the body of a character who stands in the area by themselves, whose ID it has. The character's
    /// own position says where they are and this body follows it, as the party's body follows the party.
    /// </summary>
    public bool IsPerson { get; init; }

    /// <summary>For a person's body, its placement as last worked out from them; not saved.</summary>
    internal BodyPlacement? Person { get; set; }

    /// <summary>For a person's body: when it next takes a step of its daily round.</summary>
    public long RestsUntilMs { get; set; }

    public int X { get; set; }

    public int Y { get; set; }

    public Facing Facing { get; set; }

    /// <summary>Optional continuous 3D world pose (Tales axes: X east, Y south, Z up).</summary>
    public double? WorldX { get; set; }

    public double? WorldY { get; set; }

    public double? WorldZ { get; set; }

    /// <summary>Optional continuous clockwise yaw in degrees (0 = north, 90 = east).</summary>
    public double? Yaw { get; set; }

    /// <summary>Whether this body carries a continuous 3D world position.</summary>
    public bool HasWorldPose => WorldX.HasValue && WorldY.HasValue && WorldZ.HasValue;

    /// <summary>Whether this body was provoked into hostility (persisted in saves).</summary>
    public bool Provoked { get; set; }

    /// <summary>Who attacked it last while it is provoked: a character's ID, or a body's that acts as itself (persisted in saves).</summary>
    public string? ProvokedBy { get; set; }

    /// <summary>Optional spawner ID that created this body.</summary>
    public string? SpawnerId { get; set; }

    /// <summary>How far, all in all, water and blasts have taken it, apart from its own steps (not saved).</summary>
    public SpatialVec3 Taken { get; internal set; }

    /// <summary>Transient Engine spatial solver continuation for continuous 3D character movement (not saved).</summary>
    internal SpatialContinuation NavContinuation { get; set; }

    internal ulong NavSequence { get; set; }

    /// <summary>The Engine's side of its last step in a current, apart from its own walking, which goes in longer steps. A save keeps only that it falls.</summary>
    internal SpatialContinuation CarriedContinuation { get; set; }

    /// <summary>When a current next tries to move it, after it could not (not saved).</summary>
    internal long CarriedAgainMs { get; set; }

    /// <summary>Whether its last step was refused because it is stuck, which is reported once (not saved).</summary>
    internal bool Stuck { get; set; }

    /// <summary>Transient stop/resume hysteresis flag so settled follow_party companions stay rock-steady (#11878).</summary>
    internal bool FollowSettled { get; set; }

    /// <summary>Optional script-assigned continuous movement goal (<c>set_body_goal</c>), persisted across save/load.</summary>
    public ScriptBodyGoal? ScriptGoal { get; set; }

    /// <summary>Marks that external code moved/teleported/carried this body and the Engine crowd needs <c>Place</c> before stepping (not saved).</summary>
    internal bool CrowdNeedsPlace { get; set; }

    /// <summary>Guards against firing duplicate <c>tactics.body_goal_arrived</c> events for the same goal (not saved).</summary>
    internal bool CrowdArrivedEmitted { get; set; }

    /// <summary>Last locomotion state reported by Engine crowd readback (not saved).</summary>
    public SpatialCrowdState? LastCrowdState { get; internal set; }

    /// <summary>Seconds others have held/blocked this body in Engine crowd readback (not saved).</summary>
    public float LastCrowdHeldSeconds { get; internal set; }

    /// <summary>Remaining path distance in metres reported by Engine crowd readback (not saved).</summary>
    public float LastCrowdDistanceLeft { get; internal set; }

    /// <summary>Shoulder-turn squeeze factor (0..1) in narrow presses reported by Engine crowd readback (not saved).</summary>
    public float LastCrowdSideways { get; internal set; }

    /// <summary>Whether this body's active goal avoids fluid/hazard continuous surfaces (not saved).</summary>
    internal bool LastAvoidHazards { get; set; }

    /// <summary>Pending crowd movement goal computed during Think/Sync for the next crowd step (not saved).</summary>
    internal SpatialCrowdGoal? DesiredCrowdGoal { get; set; }

    /// <summary>Effective speed multiplier for this body's current crowd goal (not saved).</summary>
    internal double DesiredSpeedScale { get; set; } = 1.0;

    /// <summary>Optional hostile target body ID this body should keep facing while moving/shooting in the crowd (not saved).</summary>
    internal string? CrowdFaceTargetId { get; set; }

    /// <summary>Sets continuous 3D world coordinates and keeps integer cell/facing synced.</summary>
    public void SetWorldPose(double x, double y, double z, double yaw)
    {
        WorldX = x;
        WorldY = y;
        WorldZ = z;
        Yaw = ContinuousAreaConfig.NormalizeYaw(yaw);
        X = (int)Math.Floor(x);
        Y = (int)Math.Floor(y);
        Facing = ContinuousAreaConfig.NearestFacing(Yaw.Value);
        CrowdNeedsPlace = true;
    }

    /// <summary>The slots of its cell the body takes, from the area's slot layout.</summary>
    public List<string> Slots { get; set; } = [];

    public BodyMotion? Motion { get; set; }

    /// <summary>For a body with a route: the index of the route cell it heads for next.</summary>
    public int RouteNext { get; set; }

    /// <summary>When the body waits for a cell another body holds: its place in the queue (lower goes first).</summary>
    public long? WaitOrder { get; set; }

    /// <summary>What it remembers when it runs a behavior; null until it first thinks.</summary>
    public BehaviorMind? Mind { get; set; }

    /// <summary>The character IDs of its members (a body that isn't the party), by the ID each has in its placement.</summary>
    public SortedDictionary<string, string> Members { get; } = new(StringComparer.Ordinal);

    /// <summary>For a body whose placement names a formation: the position each member holds, by character ID.</summary>
    public SortedDictionary<string, string> Places { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Its actors' timelines: by character ID, or by the body's own ID for
    /// one with no members. An actor appears once it has acted.
    /// </summary>
    public SortedDictionary<string, ActorState> Actors { get; } = new(StringComparer.Ordinal);

    public BodyPose Pose => new(X, Y, Facings.Name(Facing), Slots.ToList());

    public BodyPose? Destination => Motion is BodyMotion motion ? new(motion.X, motion.Y, Facings.Name(motion.Facing), motion.Slots) : null;
}

/// <summary>The tactics domain's saved state: every area's bodies, as they stand and move.</summary>
public sealed partial class TacticsState
{
    /// <summary>
    /// Transient counter bumped whenever a continuous tactical body's world pose
    /// changes without necessarily emitting a <see cref="PlayFact"/> (for example,
    /// silent wander/patrol steps), so hosts refresh scene figures smoothly without
    /// spamming the Journal.
    /// </summary>
    public long VisualVersion { get; internal set; }
    /// <summary>Bodies by area qualified ID, then body ID. An area appears once its bodies have been placed.</summary>
    public SortedDictionary<string, SortedDictionary<string, TacticalBody>> Areas { get; } = new(StringComparer.Ordinal);

    /// <summary>Where the character <paramref name="id"/> is a member of a placed body other than the party's: the area, the body and their ID in it.</summary>
    public (string Area, TacticalBody Body, string Member)? WhereIs(string id)
    {
        foreach ((string area, SortedDictionary<string, TacticalBody> bodies) in Areas)
        {
            foreach (TacticalBody body in bodies.Values)
            {
                foreach ((string member, string character) in body.Members)
                {
                    if (character == id)
                    {
                        return (area, body, member);
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The member places people have left for good, by area qualified ID, each as "&lt;body&gt;:&lt;member&gt;": whoever left
    /// has a life of their own now, so nobody is made or brought back to fill one.
    /// </summary>
    public SortedDictionary<string, SortedSet<string>> Vacated { get; } = new(StringComparer.Ordinal);

    internal static string PlaceIn(string body, string member) => $"{body}:{member}";

    internal bool IsVacated(string area, string body, string member) =>
        Vacated.TryGetValue(area, out SortedSet<string>? places) && places.Contains(PlaceIn(body, member));

    /// <summary>The spawned <paramref name="bodies"/> of an area are gone; those spawned next under the same IDs are other people, so every place in them is free.</summary>
    internal void RefillSpawned(string area, IReadOnlyCollection<string> bodies)
    {
        if (Vacated.TryGetValue(area, out SortedSet<string>? places))
        {
            places.RemoveWhere(place => bodies.Contains(place[..place.LastIndexOf(':')]));
        }
    }

    /// <summary>
    /// Takes the character <paramref name="id"/> out of the body they are a member of, standing or fallen, if any. A
    /// body its last member leaves is gone. Whoever calls this says where they are next.
    /// </summary>
    internal void TakeOut(string id)
    {
        if (FallenWith(id) is FallenBody fallen)
        {
            if (Leave(fallen.Area, fallen.Body, id))
            {
                Fallen.Remove(fallen);
            }
        }
        else if (WhereIs(id) is (string area, TacticalBody body, _) && Leave(area, body, id))
        {
            Areas[area].Remove(body.Id);
            VisualVersion++;
        }
    }

    /// <summary>Whether <paramref name="body"/> has nobody left once the character has gone.</summary>
    private bool Leave(string area, TacticalBody body, string id)
    {
        if (body.IsPerson)
        {
            // A party's body goes on with the others.
            body.Members.Remove(id);
            body.Places.Remove(id);
            body.Actors.Remove(id);
            return body.Members.Count == 0;
        }

        string member = body.Members.First(entry => entry.Value == id).Key;
        body.Members.Remove(member);
        body.Places.Remove(id);
        body.Actors.Remove(id);
        if (!Vacated.TryGetValue(area, out SortedSet<string>? places))
        {
            places = new SortedSet<string>(StringComparer.Ordinal);
            Vacated[area] = places;
        }

        places.Add(PlaceIn(body.Id, member));
        return body.Members.Count == 0;
    }

    /// <summary>The area, moment and <see cref="Characters.CharacterCollection.Moves"/> that people's bodies were last brought in line with; not saved.</summary>
    internal (string Area, long AtMs, long Moves)? PeopleSeen { get; set; }

    /// <summary>Whether the character or party <paramref name="id"/>, which goes about <paramref name="area"/> by itself, has a body there, standing or fallen.</summary>
    internal bool HasBody(string area, string id) =>
        (Areas.TryGetValue(area, out SortedDictionary<string, TacticalBody>? bodies) && bodies.TryGetValue(id, out TacticalBody? body) && body.IsPerson)
        || Fallen.Any(fallen => fallen.Body.IsPerson && fallen.Body.Id == id && fallen.Area == area);

    /// <summary>The next waiting body's place in the queue.</summary>
    public long NextWait { get; set; }

    /// <summary>The bodies defeated for good, by area qualified ID: they are never placed again.</summary>
    public SortedDictionary<string, SortedSet<string>> Defeated { get; } = new(StringComparer.Ordinal);

    /// <summary>The game time the domain is working at (a command's step boundary, a clock step's start or a commit). Not saved: set before every use.</summary>
    internal long NowMs { get; set; }

    /// <summary>The clock time (<see cref="Kernel.Clock.KernelClock.PresentMs"/>) when <see cref="NowMs"/> was set; not saved.</summary>
    internal long NowSetAtMs { get; set; } = -1;

    /// <summary>Transient world center &amp; body ID of the most recently defeated body (used as default origin for on_defeat blast events).</summary>
    internal SpatialVec3? LastDefeatedPos { get; set; }

    internal string? LastDefeatedBodyId { get; set; }

    /// <summary>Transient FIFO blast chain queue and deduplication set preventing double-detonation or recursion overflow.</summary>
    internal Queue<(Definitions.Definition Event, SpatialVec3 Origin, string? SourceBodyId)> PendingBlasts { get; } = new();

    internal HashSet<string> DetonatedBlastBodies { get; } = new(StringComparer.Ordinal);

    internal bool RunningBlastQueue { get; set; }

    /// <summary>
    /// The game time for something that happens outside the domain's own work (an event,
    /// a command): the time the domain is working at when the clock hasn't moved since it
    /// was set (a commit's millisecond, mid-step), else the clock's present. None depends on what ran before a save,
    /// so play after loading matches play straight through.
    /// </summary>
    internal long Now(Kernel.Clock.KernelClock clock) =>
        NowSetAtMs == clock.PresentMs ? NowMs : clock.PresentMs;
}

/// <summary>
/// <c>{ "areas": { "&lt;area&gt;": { "&lt;body&gt;": { "at": [x, y], "facing", "slots": [...],
/// "route_next"?, "wait"?, "members"?: { "&lt;member&gt;": character ID }, "places"?: { "&lt;character&gt;": position }, "actors"?: { "&lt;actor&gt;": { "action"?: { "id", "phase", "phase_start_ms",
/// "durations_ms": [4], "item_slot"?, "follow_up"?, "target"?, "order"? }, "cooldowns"?: { "&lt;action&gt;": ms }, "ready_ms"? } }, "motion"?: { "kind", "to": [x, y], "facing", "slots", "start_ms", "end_ms" } } } },
/// "next_wait"?, "fallen"?: [ { "area", "id", "name", "expires_at_ms", "body": as an area's } ], "defeated"?: { "&lt;area&gt;": [ body IDs ] }, "vacated"?: { "&lt;area&gt;": [ "body:member" ] }, "projectiles"?: [ see <see cref="Projectile"/> ], "next_projectile"? }</c>.
/// </summary>
public sealed partial class TacticsSection : StateSection<TacticsState>
{
    private static readonly string[] MotionKinds = ["step", "dodge", "turn"];

    public override string Id => "tactics";

    public override int Version => 9;

    public override TacticsState Create() => new();

    public override void Write(Utf8JsonWriter writer, TacticsState state)
    {
        writer.WriteStartObject("areas");
        foreach ((string area, SortedDictionary<string, TacticalBody> bodies) in state.Areas)
        {
            writer.WriteStartObject(area);
            foreach (TacticalBody body in bodies.Values)
            {
                writer.WritePropertyName(body.Id);
                WriteBody(writer, body);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
        if (state.NextWait != 0)
        {
            writer.WriteNumber("next_wait", state.NextWait);
        }

        WriteByArea(writer, "defeated", state.Defeated);
        WriteByArea(writer, "vacated", state.Vacated);
        WriteProjectiles(writer, state);
        WriteContinuousExtensions(writer, state);
    }

    private static void WriteBody(Utf8JsonWriter writer, TacticalBody body)
    {
        writer.WriteStartObject();
        if (body.IsPerson)
        {
            writer.WriteBoolean("person", true);
        }

        if (body.RestsUntilMs != 0)
        {
            writer.WriteNumber("rests_until_ms", body.RestsUntilMs);
        }

        WriteCell(writer, "at", body.X, body.Y);
        writer.WriteString("facing", Facings.Name(body.Facing));
        WriteSlots(writer, body.Slots);
        if (body.RouteNext != 0)
        {
            writer.WriteNumber("route_next", body.RouteNext);
        }

        if (body.WaitOrder is long wait)
        {
            writer.WriteNumber("wait", wait);
        }

        WriteActors(writer, body);
        WriteMind(writer, body);
        WriteMembers(writer, body);
        WriteBodyContinuous(writer, body);
        if (body.Motion is BodyMotion motion)
        {
            writer.WriteStartObject("motion");
            writer.WriteString("kind", motion.Kind);
            WriteCell(writer, "to", motion.X, motion.Y);
            writer.WriteString("facing", Facings.Name(motion.Facing));
            WriteSlots(writer, motion.Slots);
            writer.WriteNumber("start_ms", motion.StartMs);
            writer.WriteNumber("end_ms", motion.EndMs);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    public override TacticsState Read(JsonElement json, StateReadContext context)
    {
        TacticsState state = new();
        ReadRespawnBeforeAreas(json, state);
        // Before the areas: a spawned body's placement comes from its dynamic_bodies record.
        ReadContinuousExtensions(json, state, context);
        if (json.TryGetProperty("next_wait", out JsonElement nextWait))
        {
            if (nextWait.TryGetInt64(out long next) && next >= 0)
            {
                state.NextWait = next;
            }
            else
            {
                context.Error("$.next_wait", "next_wait is a whole number, 0 or more.");
            }
        }

        if (!json.TryGetProperty("areas", out JsonElement areas) || areas.ValueKind != JsonValueKind.Object)
        {
            context.Error("$.areas", "areas is an object of each area's bodies.");
            return state;
        }

        foreach (JsonProperty area in areas.EnumerateObject())
        {
            string areaPath = $"$.areas.{area.Name}";
            TacticsArea? setup = TacticsArea.Find(context.Definitions, area.Name);
            if (setup is null)
            {
                context.Dropped(areaPath, $"The loaded modules declare no tactics for area '{area.Name}'; its bodies are left out.");
                continue;
            }

            SortedDictionary<string, TacticalBody> bodies = new(StringComparer.Ordinal);
            foreach (JsonProperty entry in area.Value.EnumerateObject())
            {
                string path = $"{areaPath}.{entry.Name}";
                if (ReadPerson(entry.Name, entry.Value, path, context) is TacticalBody person)
                {
                    bodies[person.Id] = person;
                    continue;
                }

                BodyPlacement? placement = setup.ResolvePlacement(entry.Name, state);
                if (placement is null)
                {
                    context.Dropped(path, $"The tactics for '{area.Name}' no longer place a body '{entry.Name}'; it is left out.");
                    continue;
                }

                if (ReadPlacedBody(entry.Name, entry.Value, placement, ContinuousAreaConfig.IsContinuous(setup.Area as Definition), path, context) is TacticalBody body)
                {
                    bodies[body.Id] = body;
                }
            }

            state.Areas[area.Name] = bodies;
        }

        ReadFallen(json, state, context);
        ReadByArea(json, "defeated", "defeated bodies", "body IDs", state.Defeated, context);
        ReadByArea(json, "vacated", "vacated places", "\"body:member\" places", state.Vacated, context);
        ReadProjectiles(json, state, context);
        return state;
    }

    private static void ReadFallen(JsonElement json, TacticsState state, StateReadContext context)
    {
        if (!json.TryGetProperty("fallen", out JsonElement list))
        {
            return;
        }

        int index = 0;
        foreach (JsonElement entry in list.EnumerateArray())
        {
            string path = $"$.fallen[{index++}]";
            string area = entry.GetProperty("area").GetString()!;
            string id = entry.GetProperty("id").GetString()!;
            if (ReadPerson(id, entry.GetProperty("body"), $"{path}.body", context) is TacticalBody person)
            {
                state.Fallen.Add(new FallenBody(area, person, entry.GetProperty("name").GetString()!, entry.GetProperty("expires_at_ms").GetInt64()));
                continue;
            }

            TacticsArea? setup = TacticsArea.Find(context.Definitions, area);
            if (setup?.ResolvePlacement(id, state) is not BodyPlacement placement)
            {
                context.Dropped(path, $"The tactics for '{area}' no longer place a body '{id}'; the fallen one is left out.");
                continue;
            }

            if (ReadPlacedBody(id, entry.GetProperty("body"), placement, ContinuousAreaConfig.IsContinuous(setup.Area as Definition), $"{path}.body", context) is TacticalBody body)
            {
                state.Fallen.Add(new FallenBody(area, body, entry.GetProperty("name").GetString()!, entry.GetProperty("expires_at_ms").GetInt64()));
            }
        }
    }

    /// <summary>
    /// Reads the body of someone who stands in the area by themselves, or null when it isn't one. It is brought in line
    /// with them when the area next runs.
    /// </summary>
    private static TacticalBody? ReadPerson(string id, JsonElement json, string path, StateReadContext context)
    {
        if (!json.TryGetProperty("person", out JsonElement person) || person.ValueKind != JsonValueKind.True || ReadBody(id, json, path, context) is not TacticalBody body)
        {
            return null;
        }

        if (!json.TryGetProperty("members", out JsonElement members))
        {
            body.Members[id] = id;
        }
        else
        {
            foreach (JsonProperty member in members.EnumerateObject())
            {
                body.Members[member.Name] = member.Name;
            }
        }

        ReadBodyContinuous(body, json);
        return body;
    }

    private static TacticalBody? ReadPlacedBody(string id, JsonElement json, BodyPlacement placement, bool continuous, string path, StateReadContext context)
    {
        if (ReadBody(id, json, path, context) is not TacticalBody body)
        {
            return null;
        }

        KeepMind(body, placement, continuous, path, context);
        ReadMembers(body, json, placement, path, context);
        ReadBodyContinuous(body, json);
        return body;
    }

    private static TacticalBody? ReadBody(string id, JsonElement json, string path, StateReadContext context)
    {
        TacticalBody body = new(id) { IsPerson = json.TryGetProperty("person", out JsonElement person) && person.ValueKind == JsonValueKind.True };
        if (json.TryGetProperty("rests_until_ms", out JsonElement rests) && rests.TryGetInt64(out long until))
        {
            body.RestsUntilMs = until;
        }

        if (!TryCell(json, "at", out int x, out int y) || !TryFacing(json, out Facing facing) || !TrySlots(json, out List<string> slots))
        {
            context.Error(path, "A body has at [x, y], a facing and its slots.");
            return null;
        }

        (body.X, body.Y, body.Facing, body.Slots) = (x, y, facing, slots);
        if (json.TryGetProperty("route_next", out JsonElement routeNext))
        {
            if (!routeNext.TryGetInt32(out int next) || next < 0)
            {
                context.Error($"{path}.route_next", "route_next is a route index, 0 or more.");
                return null;
            }

            body.RouteNext = next;
        }

        if (json.TryGetProperty("wait", out JsonElement wait))
        {
            if (!wait.TryGetInt64(out long order) || order < 0)
            {
                context.Error($"{path}.wait", "wait is a queue place, 0 or more.");
                return null;
            }

            body.WaitOrder = order;
        }

        if (!ReadActors(body, json, path, context) || !ReadMind(body, json, path, context))
        {
            return null;
        }

        if (json.TryGetProperty("motion", out JsonElement motion))
        {
            string? kind = motion.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String ? kindEl.GetString() : null;
            if (kind is null || !MotionKinds.Contains(kind)
                || !TryCell(motion, "to", out int toX, out int toY)
                || !TryFacing(motion, out Facing toFacing)
                || !TrySlots(motion, out List<string> toSlots)
                || !motion.TryGetProperty("start_ms", out JsonElement startEl) || !startEl.TryGetInt64(out long start) || start < 0
                || !motion.TryGetProperty("end_ms", out JsonElement endEl) || !endEl.TryGetInt64(out long end) || end < start)
            {
                context.Error($"{path}.motion", "A motion has a kind (step, dodge or turn), to [x, y], a facing, slots, start_ms and end_ms (not before start_ms).");
                return null;
            }

            body.Motion = new BodyMotion(kind, toX, toY, toFacing, toSlots, start, end);
        }

        return body;
    }

    private static void WriteActors(Utf8JsonWriter writer, TacticalBody body)
    {
        List<KeyValuePair<string, ActorState>> acting = body.Actors.Where(entry => !entry.Value.IsIdle).ToList();
        if (acting.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("actors");
        foreach ((string id, ActorState actor) in acting)
        {
            writer.WriteStartObject(id);
            if (actor.Action is RunningAction action)
            {
                writer.WriteStartObject("action");
                writer.WriteString("id", action.Action);
                writer.WriteString("phase", action.PhaseName);
                writer.WriteNumber("phase_start_ms", action.PhaseStartMs);
                writer.WriteStartArray("durations_ms");
                foreach (long duration in action.Durations)
                {
                    writer.WriteNumberValue(duration);
                }

                writer.WriteEndArray();
                if (action.Item is ItemBinding item)
                {
                    writer.WriteNumber("item_slot", item.SlotToSave);
                }

                if (action.FollowUp)
                {
                    writer.WriteBoolean("follow_up", true);
                }

                if (action.Target is string target)
                {
                    writer.WriteString("target", target);
                }

                if (action.Holding)
                {
                    writer.WriteBoolean("holding", true);
                }

                if (action.FullChargeMs > 0)
                {
                    writer.WriteNumber("full_charge_ms", action.FullChargeMs);
                }

                if (action.MaxHoldMs > 0)
                {
                    writer.WriteNumber("max_hold_ms", action.MaxHoldMs);
                }

                if (action.Charge != 0m)
                {
                    writer.WriteNumber("charge", action.Charge);
                }

                if (action.HeldMs > 0)
                {
                    writer.WriteNumber("held_ms", action.HeldMs);
                }

                if (action.Order is RoundOrder order)
                {
                    writer.WritePropertyName("order");
                    WriteOrder(writer, order);
                }

                writer.WriteEndObject();
            }

            if (actor.Cooldowns.Count > 0)
            {
                writer.WriteStartObject("cooldowns");
                foreach ((string cooled, long until) in actor.Cooldowns)
                {
                    writer.WriteNumber(cooled, until);
                }

                writer.WriteEndObject();
            }

            if (actor.ReadyMs > 0)
            {
                writer.WriteNumber("ready_ms", actor.ReadyMs);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static bool ReadActors(TacticalBody body, JsonElement json, string path, StateReadContext context)
    {
        if (!json.TryGetProperty("actors", out JsonElement actors))
        {
            return true;
        }

        if (actors.ValueKind != JsonValueKind.Object)
        {
            context.Error($"{path}.actors", "actors is an object of each actor's timeline.");
            return false;
        }

        foreach (JsonProperty entry in actors.EnumerateObject())
        {
            string actorPath = $"{path}.actors.{entry.Name}";
            ActorState actor = new();
            if (entry.Value.TryGetProperty("action", out JsonElement action))
            {
                if (ReadAction(action, actorPath, context) is not RunningAction running)
                {
                    return false;
                }

                actor.Action = running;
            }

            if (entry.Value.TryGetProperty("cooldowns", out JsonElement cooldowns))
            {
                foreach (JsonProperty cooldown in cooldowns.EnumerateObject())
                {
                    if (!cooldown.Value.TryGetInt64(out long until) || until < 0)
                    {
                        context.Error($"{actorPath}.cooldowns.{cooldown.Name}", "A cooldown is the game millisecond the action may start again.");
                        return false;
                    }

                    actor.Cooldowns[cooldown.Name] = until;
                }
            }

            if (entry.Value.TryGetProperty("ready_ms", out JsonElement ready))
            {
                if (!ready.TryGetInt64(out long readyMs) || readyMs < 0)
                {
                    context.Error($"{actorPath}.ready_ms", "ready_ms is the game millisecond the actor may act again.");
                    return false;
                }

                actor.ReadyMs = readyMs;
            }

            body.Actors[entry.Name] = actor;
        }

        return true;
    }

    private static RunningAction? ReadAction(JsonElement json, string path, StateReadContext context)
    {
        string? id = json.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
        string? phase = json.TryGetProperty("phase", out JsonElement phaseEl) && phaseEl.ValueKind == JsonValueKind.String ? phaseEl.GetString() : null;
        int phaseIndex = phase is null ? -1 : TacticsActionTypes.Phases.ToList().IndexOf(phase);
        List<long> durations = [];
        bool durationsRead = json.TryGetProperty("durations_ms", out JsonElement durationsEl)
            && durationsEl.ValueKind == JsonValueKind.Array
            && durationsEl.GetArrayLength() == 4
            && durationsEl.EnumerateArray().All(duration => duration.TryGetInt64(out long ms) && ms >= 0);
        if (durationsRead)
        {
            durations.AddRange(durationsEl.EnumerateArray().Select(duration => duration.GetInt64()));
        }

        int? slot = null;
        if (json.TryGetProperty("item_slot", out JsonElement slotEl))
        {
            slot = slotEl.TryGetInt32(out int value) && value >= -1 ? value : -2;
        }

        if (id is null || context.Definitions.Find(TacticsActionTypes.TimedAction.Name, id) is null
            || phaseIndex < 0
            || !json.TryGetProperty("phase_start_ms", out JsonElement startEl) || !startEl.TryGetInt64(out long start) || start < 0
            || !durationsRead
            || slot < -1)
        {
            context.Error($"{path}.action", "An action has the id of a timed_action the modules declare, a phase (windup, commit, effect or recovery), phase_start_ms, durations_ms (four whole numbers, 0 or more) and optionally item_slot.");
            return null;
        }

        bool followUp = json.TryGetProperty("follow_up", out JsonElement followEl) && followEl.ValueKind == JsonValueKind.True;
        string? target = json.TryGetProperty("target", out JsonElement targetEl) && targetEl.ValueKind == JsonValueKind.String ? targetEl.GetString() : null;
        bool holding = json.TryGetProperty("holding", out JsonElement holdEl) && holdEl.ValueKind == JsonValueKind.True;
        long fullChargeMs = json.TryGetProperty("full_charge_ms", out JsonElement fullEl) && fullEl.TryGetInt64(out long fc) && fc >= 0 ? fc : 0;
        long maxHoldMs = json.TryGetProperty("max_hold_ms", out JsonElement maxEl) && maxEl.TryGetInt64(out long mh) && mh >= 0 ? mh : 0;
        decimal charge = json.TryGetProperty("charge", out JsonElement chEl) && chEl.TryGetDecimal(out decimal ch) ? Math.Clamp(ch, 0m, 1m) : 0m;
        long heldMs = json.TryGetProperty("held_ms", out JsonElement heldEl) && heldEl.TryGetInt64(out long hm) && hm >= 0 ? hm : 0;
        RoundOrder? order = json.TryGetProperty("order", out JsonElement orderEl) ? ReadOrder(orderEl) : null;
        return new RunningAction(id, phaseIndex, start, durations, slot is int saved ? ItemBinding.Saved(saved) : null, followUp, target, holding, fullChargeMs, maxHoldMs, charge, heldMs, order);
    }

    private static void WriteCell(Utf8JsonWriter writer, string name, int x, int y)
    {
        writer.WriteStartArray(name);
        writer.WriteNumberValue(x);
        writer.WriteNumberValue(y);
        writer.WriteEndArray();
    }

    private static void WriteSlots(Utf8JsonWriter writer, IEnumerable<string> slots)
    {
        writer.WriteStartArray("slots");
        foreach (string slot in slots)
        {
            writer.WriteStringValue(slot);
        }

        writer.WriteEndArray();
    }

    private static bool TryCell(JsonElement json, string name, out int x, out int y)
    {
        x = y = 0;
        return json.TryGetProperty(name, out JsonElement cell)
            && cell.ValueKind == JsonValueKind.Array
            && cell.GetArrayLength() == 2
            && cell[0].TryGetInt32(out x)
            && cell[1].TryGetInt32(out y);
    }

    private static bool TryFacing(JsonElement json, out Facing facing)
    {
        facing = Facing.North;
        return json.TryGetProperty("facing", out JsonElement value)
            && value.ValueKind == JsonValueKind.String
            && Facings.TryParse(value.GetString()!, out facing);
    }

    private static bool TrySlots(JsonElement json, out List<string> slots)
    {
        slots = [];
        if (!json.TryGetProperty("slots", out JsonElement value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
        {
            return false;
        }

        foreach (JsonElement slot in value.EnumerateArray())
        {
            if (slot.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            slots.Add(slot.GetString()!);
        }

        return true;
    }
}
