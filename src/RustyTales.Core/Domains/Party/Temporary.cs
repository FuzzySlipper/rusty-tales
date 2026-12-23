using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>How long a character stays, and whom they came for.</summary>
public sealed class TemporaryStay
{
    /// <summary>How long they stay once they are in a campaign, or null once <see cref="EndsMs"/> says when that is.</summary>
    public long? LastsMs { get; set; }

    /// <summary>The game time they leave at, or null when they stay for good.</summary>
    public long? EndsMs { get; set; }

    /// <summary>ID of the character they are bound to, or null.</summary>
    public string? BoundTo { get; set; }

    /// <summary>Whether what they have goes with them, instead of dropping where they stood.</summary>
    public bool ItemsVanish { get; set; }
}

/// <summary>A character whose time runs out, who came for someone, or both: its <c>temporary</c> block and <see cref="TemporaryStay"/>.</summary>
public sealed class TemporaryCapability : CharacterCapability<TemporaryStay>
{
    internal const string Drop = "drop";

    internal const string Vanish = "vanish";

    internal static Field Items { get; } = new("items", new EnumKind([Drop, Vanish]), false, "What happens to what it has when it goes: \"drop\" (default) leaves it where it stood, or with whoever it is bound to when it is on no map; \"vanish\" takes it along. Its money goes to whoever it is bound to.");

    public override string Id => "temporary";

    public override int Version => 1;

    public override DefinitionType Shape { get; } = new(
        "temporary",
        "How long it stays. When its time is up it is gone: character.removed is raised and it leaves the campaign, in a fight or out of one. Game time counts, so no time passes while the player plans a turn. summon and set_temporary can bind it to someone it then follows. Someone who is all that is left of the player's party stays until another is in it.",
        [
            new("lasts_ms", new IntegerKind(), true, "How long it stays from when it is made, in milliseconds of game time."),
            Items,
        ],
        """{ "lasts_ms": 60000, "items": "vanish" }""");

    public override ScriptRecord ScriptView { get; } = new(
        "TemporaryInfo",
        "How long a character stays and whom it came for.",
        [
            new("ends_ms", ExprType.Number, "The game time (campaign.game_ms) it leaves at, or null when it stays for good.", Nullable: true),
            new("bound_to", ExprType.Text, "ID of the character it is bound to, or null.", Nullable: true),
            new("items", ExprType.Text, "What happens to what it has when it goes: \"drop\" or \"vanish\"."),
        ]);

    public override void CheckDefinition(IDefinition definition, JsonElement block, Action<string, string> report)
    {
        if (block.GetProperty("lasts_ms").GetInt64() < 1)
        {
            report("$.lasts_ms", "lasts_ms must be at least 1.");
        }
    }

    public override TemporaryStay Create(IDefinition definition, JsonElement block, IDefinitionLookup definitions, DiceRoller dice) => new()
    {
        LastsMs = block.GetProperty("lasts_ms").GetInt64(),
        ItemsVanish = block.OptionalText("items") == Vanish,
    };

    public override void Write(Utf8JsonWriter writer, TemporaryStay state)
    {
        if (state.LastsMs is long lasts)
        {
            writer.WriteNumber("lasts_ms", lasts);
        }

        if (state.EndsMs is long ends)
        {
            writer.WriteNumber("ends_ms", ends);
        }

        if (state.BoundTo is not null)
        {
            writer.WriteString("bound_to", state.BoundTo);
        }

        if (state.ItemsVanish)
        {
            writer.WriteString("items", Vanish);
        }
    }

    private static readonly ObjectKind Saved = new(
    [
        new("lasts_ms", new IntegerKind(), false, ""),
        new("ends_ms", new IntegerKind(), false, ""),
        new("bound_to", new TextKind(), false, ""),
        Items,
    ]);

    public override TemporaryStay Read(JsonElement json, IDefinitionLookup definitions, Action<string, string> error, Action<string, string> dropped)
    {
        if (Saved.ShapeError(json, "$") is string problem)
        {
            error("$", problem);
            return new TemporaryStay();
        }

        return new TemporaryStay
        {
            LastsMs = json.TryGetProperty("lasts_ms", out JsonElement lasts) ? lasts.GetInt64() : null,
            EndsMs = json.TryGetProperty("ends_ms", out JsonElement ends) ? ends.GetInt64() : null,
            BoundTo = json.OptionalText("bound_to"),
            ItemsVanish = json.OptionalText("items") == Vanish,
        };
    }

    public override TemporaryStay Copy(TemporaryStay state) => new()
    {
        LastsMs = state.LastsMs,
        EndsMs = state.EndsMs,
        BoundTo = state.BoundTo,
        ItemsVanish = state.ItemsVanish,
    };

    public override ScriptArg ViewField(TemporaryStay state, string field) => field switch
    {
        "ends_ms" => state.EndsMs is long ends ? ScriptArg.Of(ends) : ScriptArg.Null,
        "bound_to" => state.BoundTo is string id ? ScriptArg.Of(id) : ScriptArg.Null,
        _ => ScriptArg.Of(state.ItemsVanish ? Vanish : Drop),
    };
}

/// <summary>A character left the campaign: their time was up, they were sent away or they were deleted.</summary>
public sealed record CharacterRemovedFact(string Character, string Name, string Reason) : PlayFact
{
    public override string Kind => "character_removed";

    public override string Describe() => $"{Name} is gone.";

    public override (string Key, object Value)? Details => ("character", new { id = Character, name = Name, reason = Reason });
}

/// <summary>Characters who came for a while or for someone, and the one way anyone leaves the campaign.</summary>
internal sealed class TemporaryCharacters(CampaignRunner runner)
{
    /// <summary>What a character's own time or a script's word ended.</summary>
    internal const string Expired = "expired";

    internal const string Dismissed = "dismissed";

    internal const string Deleted = "deleted";

    internal const string BodyIsGone = "body_gone";

    internal const string FightOver = "fight_over";

    private static readonly DefinitionType SetTemporary = new(
        "set_temporary",
        "Changes how long a character stays, whom it is bound to and what happens to what it has when it goes. What isn't given stays as it is.",
        [
            new("character", new TextKind(), true, "The character's ID."),
            new("lasts_ms", new OrNullKind(new IntegerKind()), false, "How long it stays from now, in milliseconds of game time: 0 sends it away at once, null keeps it for good."),
            new("bound_to", new OrNullKind(new TextKind()), false, "ID of the character it is bound to, or null for nobody. Unless its behavior gives it another movement, it follows them wherever they go. It joins a turn-based fight on their side when it is up and in the same area."),
            TemporaryCapability.Items,
        ],
        """{ "op": "set_temporary", "character": "tale.imp.21", "lasts_ms": 60000, "bound_to": "tale.mage" }""");

    private CampaignState State => runner.State;

    private CharacterCollection Characters => State.Characters.AllCharacters;

    private List<Character>? _known;

    private long _knownOf;

    /// <summary>Everyone who came for a while or for someone, in ID order.</summary>
    internal IReadOnlyList<Character> All
    {
        get
        {
            if (_known is null || _knownOf != Characters.Arrivals)
            {
                _known = [.. Characters.All.Where(character => Of(character) is not null).OrderBy(character => character.Id, StringComparer.Ordinal)];
                _knownOf = Characters.Arrivals;
            }

            return _known;
        }
    }

    public static void Register(DomainRegistration domain)
    {
        domain.CharacterCapability(PartyDomain.Temporary);
        domain.ScriptOperation(new ScriptOperation(SetTemporary, (context, json) => SharedOperation.Refused(CampaignContext.Of(context).Runner.Temporaries.Set(CampaignContext.Of(context), json))));
        domain.EventPoint(RpgHooks.CharacterRemoved);
        domain.Fact("character_removed", "A character left the campaign: their time was up, a script sent them away, or they were deleted.");
        domain.ClockWork(new ClockWork(
            "characters.temporary",
            ClockPhase.Effects,
            context => CampaignContext.Of(context).Runner.Temporaries.Next() is Character next ? new ClockDeadline(ClockTimeBasis.Calendar, Of(next)!.EndsMs!.Value) : null,
            context =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                TemporaryCharacters temporaries = campaign.Runner.Temporaries;
                if (temporaries.Next() is Character next && Of(next)!.EndsMs <= StimulusEngine.CurrentGameMs(campaign.Runner))
                {
                    temporaries.SendAway(next, Expired, campaign.Dice, campaign.FactSink);
                }
            }));
    }

    internal static TemporaryStay? Of(Character character) => character.Capabilities.Find(PartyDomain.Temporary);

    /// <summary>Starts the time of someone made with one at <paramref name="nowMs"/>.</summary>
    internal static void Begin(Character character, long nowMs)
    {
        if (Of(character) is { LastsMs: long lasts } stay)
        {
            stay.EndsMs = checked(nowMs + lasts);
            stay.LastsMs = null;
        }
    }

    /// <summary>Who leaves next. Whoever is all that is left of the player's party stays until another is in it.</summary>
    private Character? Next() => All
        .Where(character => Of(character)!.EndsMs is not null && !(State.Party.Count == 1 && State.Party.Contains(character)))
        .MinBy(character => Of(character)!.EndsMs);

    /// <summary>Binds <paramref name="character"/> to <paramref name="to"/>, for as long as <paramref name="lastsMs"/> says or for good.</summary>
    internal void Bind(Character character, Character to, long? lastsMs, string? items)
    {
        TemporaryStay stay = Stay(character);
        stay.BoundTo = to.Id;
        stay.EndsMs = lastsMs is long lasts ? checked(StimulusEngine.CurrentGameMs(runner) + lasts) : stay.EndsMs;
        stay.ItemsVanish = items is null ? stay.ItemsVanish : items == TemporaryCapability.Vanish;
        character.Faction ??= Tactics.AttitudeScripts.FactionOf(new CampaignContext(runner, null, []), to);
        Changed();
    }

    /// <summary>
    /// Makes <paramref name="count"/> characters from <paramref name="template"/> for <paramref name="by"/>, outside a
    /// turn-based fight. They stand beside them and follow them, unless their behavior has them do something else.
    /// </summary>
    internal List<Character> Summon(Character by, Definition template, int count, long? lastsMs, string? items)
    {
        List<Character> made = [];
        for (int number = 0; number < count; number++)
        {
            Character arrival = CharacterMaker.Start(runner.Rules, template, template.Name);
            Characters.AddNumbered(arrival);
            CharacterMaker.Finish(runner.Rules, arrival, State);
            Bind(arrival, by, lastsMs, items);
            StandBeside(arrival, by);
            made.Add(arrival);
        }

        return made;
    }

    /// <summary>Stands <paramref name="character"/>, on no map, beside <paramref name="other"/>, who may be on none either.</summary>
    internal void StandBeside(Character character, Character other) =>
        Whereabouts.Set(runner, character, runner.Actors.BesideNow(character, other));

    /// <summary>Whoever is bound to one of <paramref name="fighters"/>, or to someone who is, and can stand by them in a fight: up, in the same area and not theirs already.</summary>
    internal List<Character> Companions(IReadOnlyList<Character> fighters)
    {
        List<Character> found = [];
        HashSet<string> with = [.. fighters.Select(fighter => fighter.Id)];
        CampaignContext context = new CampaignContext(runner, null, []);
        for (int before = -1; before != found.Count;)
        {
            before = found.Count;
            foreach (Character character in All)
            {
                if (Of(character)!.BoundTo is string to && with.Contains(to) && !with.Contains(character.Id) && !State.Party.Contains(character)
                    && character.HasVitals && !Combat.DefeatedRule.Holds(runner.Rules, character) && runner.Claims.DirectorOf(character) is null
                    && Characters.Find(to) is Character other && Whereabouts.Of(context, character)?.Area == Whereabouts.Of(context, other)?.Area)
                {
                    with.Add(character.Id);
                    found.Add(character);
                }
            }
        }

        return found;
    }

    /// <summary>
    /// <paramref name="who"/> goes: <c>character.removed</c> is raised while they are still there, then what they have is
    /// left behind or goes with them. A handler that gives them more time keeps them.
    /// </summary>
    private void SendAway(Character who, string reason, DiceRoller dice, List<PlayFact> facts)
    {
        Raise(new CampaignContext(runner, dice, facts), who, reason);
        if (Characters.Find(who.Id) != who || !(Of(who)?.EndsMs <= StimulusEngine.CurrentGameMs(runner)))
        {
            return;
        }

        runner.ItemMoves.Leaving(who);
        if (!Of(who)!.ItemsVanish)
        {
            LeaveBelongings(who);
        }

        CharacterRemovedFact gone = new(who.Id, who.Name, reason);
        if (!runner.Fights.Depart(who))
        {
            facts.Add(gone);
        }

        if (who.Party is CharacterParty party)
        {
            runner.Parties.PutOut(party, who, facts);
        }

        Remove(who);
    }

    /// <summary>
    /// <paramref name="who"/>'s body is gone: whoever the campaign keeps is on no map, and anyone else leaves it.
    /// Returns whether they left.
    /// </summary>
    internal bool BodyGone(CampaignContext context, Character who)
    {
        if (who.Keep ?? State.Characters.Ids.Named.ContainsKey(who.Id))
        {
            return false;
        }

        Leave(context, who, BodyIsGone);
        return true;
    }

    /// <summary><paramref name="who"/> leaves the campaign with what they still have, once <c>character.removed</c> has been raised.</summary>
    internal void Leave(CampaignContext context, Character who, string reason)
    {
        Raise(context, who, reason);
        if (Characters.Find(who.Id) != who || State.Party.Contains(who))
        {
            // A handler removed them itself, or took them into the player's party.
            return;
        }

        runner.ItemMoves.Leaving(who);

        if (who.Party is CharacterParty party)
        {
            runner.Parties.PutOut(party, who, context.FactSink);
        }

        Remove(who);
    }

    /// <summary>Raises <c>character.removed</c> for someone about to go.</summary>
    internal void Raise(CampaignContext context, Character who, string reason) =>
        context.Raise(
            RpgHooks.CharacterRemoved,
            new CharacterRemovedRaised(who.Id, who.Template?.QualifiedId, reason, Of(who)?.BoundTo, State.Clock.PresentMs));

    /// <summary>
    /// Takes <paramref name="who"/> out of the campaign with everything kept about them: their place, what modules keep
    /// for them, and what others had to do with them. The one way a character stops being in the campaign.
    /// </summary>
    internal (int Behaviors, int Timers) Remove(Character who)
    {
        runner.ItemMoves.Leaving(who);
        Whereabouts.Set(runner, who, null);
        if (State.Characters.SelectedId == who.Id)
        {
            State.Characters.SelectedId = null;
        }

        Characters.Remove(who);
        foreach (Character other in All.Where(other => Of(other)!.BoundTo == who.Id))
        {
            // They stay out their time by themselves.
            Of(other)!.BoundTo = null;
        }

        runner.Actors.Forget(who.Id);
        SystemicDomain.MarkClockIndexDirty(State);
        return State.Domains.Get(ScriptsSection.Instance).RemoveCharacter(who.Id);
    }

    /// <summary>
    /// Puts down what <paramref name="who"/> has where they stand, or where whoever they are bound to does, who gets it
    /// when neither is on a map. Their money is that one's.
    /// </summary>
    private void LeaveBelongings(Character who)
    {
        CampaignContext context = new CampaignContext(runner, null, []);
        Character? other = Of(who)?.BoundTo is string id ? Characters.Find(id) : null;
        Whereabouts? place = Whereabouts.Of(context, who) ?? (other is null ? null : Whereabouts.Of(context, other));
        foreach (ItemCopy copy in who.Equipment.Copies.Concat(who.Pack.Copies).ToList())
        {
            if (place is Whereabouts at)
            {
                Definition area = runner.Rules.Find(DefinitionTypes.Area, at.Area, out _)!;
                if (ContinuousAreaConfig.IsContinuous(area))
                {
                    Puzzles.AddFloorItemToState(State, area, at.CellX, at.CellY, copy, 1, at.X, at.Y, at.Z);
                }
                else
                {
                    Puzzles.AddFloorItemToState(State, area, at.CellX, at.CellY, copy);
                }
            }
            else if (other is not null && State.Party.Contains(other))
            {
                runner.Packs.Stow(State, copy, other);
            }
            else
            {
                other?.Pack.AddRect(copy, runner.Packs.Columns, runner.Packs.Spaces);
            }
        }

        foreach ((string currency, decimal amount) in who.Balances)
        {
            if (other is not null)
            {
                other.Balances[currency] = checked(other.Balances.GetValueOrDefault(currency) + amount);
            }
        }

        who.Equipment.Clear();
        who.Pack.Clear();
        who.Balances.Clear();
    }

    private string? Set(CampaignContext campaign, JsonElement json)
    {
        string id = json.GetProperty("character").GetString()!;
        if (Characters.Find(id) is not Character character)
        {
            return $"set_temporary: no character has the ID '{id}'.";
        }

        bool binds = json.TryGetProperty("bound_to", out JsonElement bound);
        string? to = binds ? bound.GetString() : null;
        if (to == id || (to is not null && Characters.Find(to) is null))
        {
            return to == id ? $"set_temporary: {character.Name} can't be bound to themselves." : $"set_temporary: no character has the ID '{to}'.";
        }

        bool timed = json.TryGetProperty("lasts_ms", out JsonElement lasts);
        long? lastsMs = timed && lasts.ValueKind == JsonValueKind.Number ? lasts.GetInt64() : null;
        if (lastsMs < 0)
        {
            return "set_temporary: lasts_ms must be at least 0.";
        }

        if (lastsMs == 0 && State.Party.Count == 1 && State.Party.Contains(character))
        {
            return $"set_temporary: {character.Name} is all that is left of the player's party.";
        }

        TemporaryStay stay = Stay(character);
        stay.BoundTo = binds ? to : stay.BoundTo;
        stay.EndsMs = lastsMs is long time ? checked(StimulusEngine.CurrentGameMs(runner) + time) : timed ? null : stay.EndsMs;
        stay.ItemsVanish = json.OptionalText("items") is string items ? items == TemporaryCapability.Vanish : stay.ItemsVanish;
        if (stay is { BoundTo: null, EndsMs: null })
        {
            character.Capabilities.Remove(PartyDomain.Temporary);
        }

        Changed();
        if (lastsMs == 0)
        {
            SendAway(character, Dismissed, campaign.Dice, campaign.FactSink);
        }

        return null;
    }

    private static TemporaryStay Stay(Character character)
    {
        if (Of(character) is not TemporaryStay stay)
        {
            stay = new TemporaryStay();
            character.Capabilities.Set(PartyDomain.Temporary, stay);
        }

        return stay;
    }

    /// <summary>Someone came to be here for a while or for someone, or no longer is.</summary>
    internal void Changed()
    {
        _known = null;
        runner.Actors.FollowersChanged();
    }
}
