using System.Globalization;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Campaigns;

/// <summary>Something that happened in play, recorded after it took effect.</summary>
public abstract record PlayFact
{
    public IReadOnlyList<DiceRoll> Rolls { get; init; } = [];

    public abstract string Kind { get; }

    public abstract string Describe();

    protected static string N(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);
}

public sealed record ArrivedFact(string Area, int X, int Y, Facing Facing) : PlayFact
{
    public override string Kind => "arrived";

    public override string Describe() => $"The party is in {Area} at [{X}, {Y}], facing {Facings.Name(Facing)}.";
}

public sealed record MovedFact(int X, int Y, Facing Facing) : PlayFact
{
    public override string Kind => "moved";

    public override string Describe() => $"The party moves to [{X}, {Y}], facing {Facings.Name(Facing)}.";
}

public sealed record TurnedFact(Facing Facing) : PlayFact
{
    public override string Kind => "turned";

    public override string Describe() => $"The party faces {Facings.Name(Facing)}.";
}

public sealed record RefusedFact(string Reason) : PlayFact
{
    public override string Kind => "refused";

    public override string Describe() => $"Can't: {Reason}";
}

public sealed record LookFact(string Area, int X, int Y, Facing Facing, IReadOnlyList<string> Sides, string? Zone, bool Dark = false) : PlayFact
{
    public override string Kind => "look";

    public override string Describe()
    {
        string zone = Zone is null ? "" : $" ({Zone})";
        return Dark
            ? $"{Area} [{X}, {Y}]{zone}, facing {Facings.Name(Facing)}. It is pitch dark."
            : $"{Area} [{X}, {Y}]{zone}, facing {Facings.Name(Facing)}. {string.Join("; ", Sides)}.";
    }
}

public sealed record SearchFact(Facing Direction, bool Found) : PlayFact
{
    public override string Kind => "search";

    public override string Describe() => Found
        ? $"The party searches the wall {Facings.Name(Direction)} and finds a secret door."
        : $"The party searches the wall {Facings.Name(Direction)} and finds nothing.";
}

public sealed record DoorFact(Facing Direction, string Method, bool Opened) : PlayFact
{
    public override string Kind => "door";

    public override string Describe() => Opened
        ? $"The party opens the door {Facings.Name(Direction)} ({Method})."
        : $"The party fails to {Method} the door {Facings.Name(Direction)}.";
}

/// <summary>The media an event brings: a picture shown, a sound played once, music that loops from now on.</summary>
public sealed record MediaFact(Definition? Picture, Definition? Sound, Definition? Music) : PlayFact
{
    public override string Kind => "media";

    public override string Describe() => string.Join(" ", new[]
    {
        Picture is null ? null : $"[picture {Picture.QualifiedId}]",
        Sound is null ? null : $"[sound {Sound.QualifiedId}]",
        Music is null ? null : $"[music {Music.QualifiedId}]",
    }.Where(part => part is not null));
}

public sealed record TextFact(string Text) : PlayFact
{
    public override string Kind => "text";

    public override string Describe() => Text;
}

/// <summary>One ruleset-selected unknown spell awarded to an active party member.</summary>
public sealed record SpellRewardFact(
    int Member,
    string Who,
    Definition? Spell,
    int? Level,
    bool Granted,
    string? Reason) : PlayFact
{
    public override string Kind => "spell_reward";

    public override string Describe() => Granted && Spell is Definition spell
        ? $"{Who} learns {spell.Name} (spell level {Level})."
        : $"{Who} receives no spell reward: {Reason}";
}

/// <summary>A member-specific perception check resolved for an expedition scope.</summary>
public sealed record PerceptionFact(
    int Member,
    string Who,
    string Scope,
    string Mode,
    CheckResult Result) : PlayFact
{
    public override string Kind => "perception";

    public override string Describe() =>
        $"{Who} resolves {Scope} as {Mode} (roll {N(Result.Roll)} + {N(Result.Bonus)} + {N(Result.Modifier)} = {N(Result.Total)}, needs {N(Result.Target)}).";
}

/// <summary>A module-authored check resolved for one active party member.</summary>
public sealed record SceneCheckFact(int Member, string Who, string Check, CheckResult Result) : PlayFact
{
    public override string Kind => "check";

    public override string Describe() =>
        $"{Who} rolls {Check} (member {Member}): {N(Result.Roll)} + {N(Result.Bonus)} + {N(Result.Modifier)} = {N(Result.Total)}, needs {N(Result.Target)}: {Result.Tier}.";
}

/// <summary>Damage applied by an authored noncombat effect.</summary>
public sealed record SceneDamageFact(int Member, string Who, Definition Track, decimal Amount, decimal Left, string? DamageType = null) : PlayFact
{
    public override string Kind => "damage";

    public override string Describe() => DamageType is null
        ? $"{Who} loses {N(Amount)} {Track.Name.ToLowerInvariant()} ({N(Left)} left)."
        : $"{Who} loses {N(Amount)} {Track.Name.ToLowerInvariant()} ({DamageType}, {N(Left)} left).";
}

/// <summary>Healing applied by an authored noncombat effect.</summary>
public sealed record SceneHealFact(int Member, string Who, Definition Track, decimal Amount, decimal Now) : PlayFact
{
    public override string Kind => "heal";

    public override string Describe() =>
        $"{Who} regains {N(Amount)} {Track.Name.ToLowerInvariant()} ({N(Now)}).";
}

/// <summary>A condition applied or removed by an authored noncombat effect.</summary>
public sealed record SceneConditionFact(int Member, string Who, string Condition, bool Applied) : PlayFact
{
    public override string Kind => Applied ? "condition_applied" : "condition_ended";

    public override string Describe() => Applied
        ? $"{Who} is {Condition}."
        : $"{Who} is no longer {Condition}.";
}

/// <summary>A permanent stat, attribute, track maximum or age mutation applied outside combat.</summary>
public sealed record SceneStatAlteredFact(int Member, string Who, string Stat, decimal Delta, decimal After) : PlayFact
{
    public override string Kind => "stat_altered";

    public override string Describe() =>
        $"{Who}'s {Stat} changes by {(Delta >= 0 ? "+" : "")}{N(Delta)} (now {N(After)}).";
}

/// <summary>An immediate practice-based skill improvement earned during exploration.</summary>
public sealed record SkillImprovedFact(int Member, string Who, string Skill, decimal Amount, decimal Total) : PlayFact
{
    public override string Kind => "skill_improved";

    public override string Describe() =>
        $"{Who}'s {Skill} improves by +{N(Amount)} (now {N(Total)})!";
}

/// <summary>A permanent level change (such as level drain) applied outside combat.</summary>
public sealed record SceneLevelAlteredFact(int Member, string Who, int Delta, int NewLevel) : PlayFact
{
    public override string Kind => "level_altered";

    public override string Describe() => Delta < 0
        ? $"{Who} loses {-Delta} level{(-Delta == 1 ? "" : "s")} (now level {NewLevel})."
        : $"{Who} gains {Delta} level{(Delta == 1 ? "" : "s")} (now level {NewLevel}).";
}

/// <summary>A party member changed class at a training ground.</summary>
public sealed record ReclassFact(
    int Member,
    string Who,
    Definition PreviousClass,
    Definition NewClass,
    int PreviousLevel,
    int AgeAdded,
    int NewAge,
    IReadOnlyList<Definition> Unequipped) : PlayFact
{
    public override string Kind => "reclass";

    public override string Describe()
    {
        string aged = AgeAdded > 0 ? $", aging {AgeAdded} year{(AgeAdded == 1 ? "" : "s")} (age {NewAge})" : "";
        string stowed = Unequipped.Count > 0 ? $"; stowed {string.Join(", ", Unequipped.Select(item => item.Name))}" : "";
        return $"{Who} changes class from {PreviousClass.Name} {PreviousLevel} to {NewClass.Name} 1{aged}{stowed}.";
    }
}

/// <summary>A presentation-only member view selection.</summary>
public sealed record ViewFact(int Member, string Who, string Mode, string Text, Definition? Picture) : PlayFact
{
    public override string Kind => "view";

    public override string Describe() =>
        $"{Who}'s {Mode} view: {Text}{(Picture is Definition picture ? $" [picture {picture.QualifiedId}]" : "")}";
}

public sealed record MenuFact(string Text, IReadOnlyList<(int Number, string Label)> Options) : PlayFact
{
    public override string Kind => "menu";

    public override string Describe() => $"{Text} {string.Join("  ", Options.Select(option => $"[{option.Number}] {option.Label}"))}";
}

public sealed record AskFact(string Text, string? Speaker, IReadOnlyList<string> Topics) : PlayFact
{
    public override string Kind => "ask";

    public override string Describe()
    {
        string chips = Topics.Count > 0 ? $" (topics: {string.Join(", ", Topics)}; or bye)" : " (ask <topic>, or bye)";
        return $"{Text}{chips}";
    }
}

public sealed record CraftFact(string RecipeName, int Member, string Who, bool Succeeded, string Summary) : PlayFact
{
    public override string Kind => "craft";

    public override string Describe() => Succeeded
        ? $"{Who} crafts {RecipeName}: {Summary}"
        : $"{Who} fails to craft {RecipeName}: {Summary}";
}

public sealed record ChoseFact(int Number, string Label) : PlayFact
{
    public override string Kind => "chose";

    public override string Describe() => $"The party chooses {Number}: {Label}.";
}

public sealed record VariableFact(string Variable, Expressions.Value Value) : PlayFact
{
    public override string Kind => "variable";

    public override string Describe() => $"{Variable} is now {Value}.";
}

public sealed record ItemsFact(bool Given, Definition Item, int Count, string? DisplayName = null) : PlayFact
{
    public override string Kind => Given ? "give" : "take";

    public override string Describe() => $"The party {(Given ? "receives" : "hands over")} {Count} × {DisplayName ?? Item.Name}.";
}

/// <summary>A single carried consumable copy was used on one party member.</summary>
public sealed record ItemUseFact(int Member, string Who, Definition Item, string? DisplayName = null) : PlayFact
{
    public override string Kind => "used";

    public override string Describe() => $"{Who} uses {DisplayName ?? Item.Name}.";
}

/// <summary>An unidentified item copy was identified.</summary>
public sealed record ItemIdentifiedFact(string Who, Definition Item, string? UnknownName) : PlayFact
{
    public override string Kind => "item_identified";

    public override string Describe() => UnknownName is null
        ? $"{Who} identifies {Item.Name}."
        : $"{Who} identifies {UnknownName} as {Item.Name}.";
}

/// <summary>A curse was lifted from a carried or equipped item copy.</summary>
public sealed record ItemUncursedFact(string Who, Definition Item) : PlayFact
{
    public override string Kind => "item_uncursed";

    public override string Describe() => $"{Who}'s {Item.Name} is uncursed.";
}

/// <summary>A charged or decaying item was spent or decayed into another item.</summary>
public sealed record ItemDecayFact(string Who, Definition From, Definition? To) : PlayFact
{
    public override string Kind => "item_decay";

    public override string Describe() => To is null
        ? $"{Who}'s {From.Name} is spent."
        : $"{Who}'s {From.Name} decays into {To.Name}.";
}

/// <summary>A spell cast outside combat by an active party member.</summary>
public sealed record SpellCastFact(
    int Member,
    string Who,
    Definition Spell,
    int? TargetMember,
    string? TargetName,
    IReadOnlyList<(Definition Track, decimal Amount, decimal Left)> Spent) : PlayFact
{
    public override string Kind => "cast";

    public override string Describe()
    {
        string target = TargetName is null ? "" : $" on {TargetName}";
        string spent = Spent.Count == 0
            ? ""
            : $" ({string.Join(", ", Spent.Select(cost => $"{N(cost.Amount)} {cost.Track.Name.ToLowerInvariant()}, {N(cost.Left)} left"))})";
        return $"{Who} casts {Spell.Name}{target}{spent}.";
    }
}

public sealed record TreasureFact(Definition? Currency, decimal Amount, IReadOnlyList<string> Items) : PlayFact
{
    public override string Kind => "treasure";

    public override string Describe()
    {
        List<string> parts = [];
        if (Currency is Definition currency && Amount != 0)
        {
            parts.Add($"{N(Amount)} {Currency.Name.ToLowerInvariant()}");
        }

        parts.AddRange(Items);
        return parts.Count == 0 ? "The party finds nothing." : $"The party finds {string.Join(", ", parts)}.";
    }
}

/// <summary>A numbered item at its purchase or resale price; carried offers also state whether the shop accepts their sale and why not.</summary>
public sealed record ShopOffer(
    int Number,
    Definition Item,
    decimal Price,
    Definition Currency,
    string? Holder = null,
    decimal? Remaining = null,
    bool Sellable = true,
    string? RefusalReason = null,
    string? DisplayName = null,
    bool Identified = true,
    bool Cursed = false,
    int? Charges = null);

public sealed record ShopFact(
    string Text,
    IReadOnlyDictionary<Definition, decimal> Balances,
    IReadOnlyList<ShopOffer> Stock,
    IReadOnlyList<ShopOffer> Carried,
    decimal? MaxBuyValue = null,
    Definition? BuyingCurrency = null,
    bool CanIdentify = false,
    bool CanUncurse = false) : PlayFact
{
    public override string Kind => "shop";

    public override string Describe()
    {
        string Offers(IReadOnlyList<ShopOffer> offers) => offers.Count == 0 ? "none" : string.Join("  ", offers.Select(offer =>
            $"[{offer.Number}] {offer.DisplayName ?? offer.Item.Name}{(offer.Holder is null ? "" : $" ({offer.Holder})")}{(offer.Remaining is decimal remaining ? $" ({N(remaining)} left)" : "")} {N(offer.Price)} {offer.Currency.Name.ToLowerInvariant()}{(offer.Sellable || offer.RefusalReason is null ? "" : $" (cannot sell: {offer.RefusalReason})")}"));
        string balances = Balances.Count == 0 ? "none" : string.Join(", ", Balances.Select(entry => $"{N(entry.Value)} {entry.Key.Name.ToLowerInvariant()}"));
        List<string> commands = ["buy <n>", "sell <n>"];
        if (CanIdentify)
        {
            commands.Add("identify <n>");
        }

        if (CanUncurse)
        {
            commands.Add("uncurse <n>");
        }

        commands.Add("leave");
        return $"{Text} Balances: {balances}. Buy: {Offers(Stock)}. Sell: {Offers(Carried)}. Commands: {string.Join(", ", commands)}.";
    }
}

public sealed record TradeFact(bool Bought, string Item, Definition Currency, decimal Amount) : PlayFact
{
    public override string Kind => Bought ? "bought" : "sold";

    public override string Describe() => $"The party {(Bought ? "buys" : "sells")} {Item} for {N(Amount)} {Currency.Name.ToLowerInvariant()}.";
}

public sealed record TempleOffer(int Number, string Label, Definition Currency, IReadOnlyList<decimal> Prices);

public sealed record TempleFact(string Text, IReadOnlyList<TempleOffer> Services) : PlayFact
{
    public override string Kind => "temple";

    public override string Describe() => $"{Text} {string.Join("  ", Services.Select(service => $"[{service.Number}] {service.Label}: {string.Join(", ", service.Prices.Select((price, member) => $"member {member + 1} {N(price)} {service.Currency.Name.ToLowerInvariant()}"))}"))}. Commands: serve <service> <member>, leave.";
}

public sealed record PartyFact(bool Joined, Definition Npc, string Name, int Members) : PlayFact
{
    public override string Kind => Joined ? "joined" : "dismissed";

    public override string Describe() => $"{Name} {(Joined ? "joins" : "leaves")} the party ({Members} members).";
}

/// <summary>The party changed its marching/formation order.</summary>
public sealed record PartyOrderFact(IReadOnlyList<string> Order) : PlayFact
{
    public override string Kind => "party_order";

    public override string Describe() => $"Party order: {string.Join(", ", Order)}.";
}

public enum FightOutcome
{
    Won,
    Lost,
    Undecided,
    Fled,
}

/// <summary>
/// One combatant as the fight began: its side (0 is the party), the monster or
/// class it is, and its value on the combat's track (its maximum when the
/// ruleset gives one).
/// </summary>
public sealed record FightMember(
    string Name,
    int Side,
    Definition? Monster,
    Definition? Class,
    decimal Start,
    decimal? Max,
    Combat.Cell? Position = null,
    string? Id = null);

/// <summary>A fight: who took part, what happened in order, and how it ended.</summary>
/// <param name="Track">The combat's track (usually hit points) that <see cref="FightMember"/> values are on.</param>
/// <param name="Ending">The finished combat as the live owner last observed it.</param>
/// <param name="Combat">The fight's setup: event, encounter, combat definition and participants.</param>
public sealed record FightFact(string Encounter, Definition Track, IReadOnlyList<FightMember> Members, IReadOnlyList<CombatFact> Facts, FightOutcome Outcome, int? FledSide, CombatObservation Ending, PendingCombatState Combat) : PlayFact
{
    public override string Kind => "combat";

    public override string Describe() => Outcome switch
    {
        FightOutcome.Won => $"Combat with {Encounter}: the party wins.",
        FightOutcome.Lost => $"Combat with {Encounter}: the party loses.",
        FightOutcome.Fled when FledSide == 0 => $"Combat with {Encounter}: the party flees.",
        FightOutcome.Fled when FledSide == 1 => $"Combat with {Encounter}: the monsters flee.",
        FightOutcome.Fled => $"Combat with {Encounter}: the fight ends by flight.",
        _ => $"Combat with {Encounter}: neither side wins before the round limit.",
    };
}

/// <summary>Experience the party earned, and each character's share.</summary>
/// <param name="Shares">Each share, forfeited when the character called on a former class this adventure.</param>
public sealed record ExperienceFact(IReadOnlyList<(string Who, decimal Amount, bool Forfeited)> Shares) : PlayFact
{
    public override string Kind => "experience";

    public override string Describe() => Shares.Count == 0
        ? "No one is standing to share the experience."
        : $"Experience: {string.Join(", ", Shares.Select(share => $"{share.Who} {N(share.Amount)}{(share.Forfeited ? " (forfeited: called on a former class)" : "")}"))}.";
}

/// <summary>A level a character gained in play, or one it has the experience for but needs choices to take.</summary>
public sealed record LevelFact(string Who, int Member, int Level, string Class, decimal Gain, string Track, bool Waiting = false) : PlayFact
{
    public override string Kind => "level";

    public override string Describe() => Waiting
        ? $"{Who} has the experience for a new level, which needs choices: level {Member} [--class <id>] [--feature <id>,...] [--boosts <id>,...]."
        : $"{Who} reaches level {Level} ({Class}): +{N(Gain)} {Track}.";
}

/// <summary>The tavern roster view: active party, waiting reserve roster, and stranded adventurers.</summary>
public sealed record TavernFact(
    string Text,
    IReadOnlyList<string> Party,
    IReadOnlyList<string> Roster,
    IReadOnlyList<string> Stranded) : PlayFact
{
    public override string Kind => "tavern";

    public override string Describe()
    {
        string party = Party.Count == 0
            ? "Party: (empty)."
            : $"Party: {string.Join("; ", Party.Select((name, i) => $"[{i + 1}] {name}"))}.";
        string roster = Roster.Count == 0
            ? "Roster: (empty)."
            : $"Roster: {string.Join("; ", Roster.Select((name, i) => $"[{i + 1}] {name}"))}.";
        string stranded = Stranded.Count == 0
            ? ""
            : $" Stranded: {string.Join("; ", Stranded)}.";
        return $"{Text} {party} {roster}{stranded} Commands: add <roster>, remove <member>, swap <member> <roster>, pool [member], divvy, leave.";
    }
}

/// <summary>An adventurer moved between the active party and the campaign roster.</summary>
public sealed record RosterFact(string Action, string Who) : PlayFact
{
    public override string Kind => "roster";

    public override string Describe() => Action switch
    {
        "added" => $"{Who} joins the active party from the roster.",
        "removed" => $"{Who} steps back into the tavern roster.",
        "swapped" => $"Party roster swapped: {Who}.",
        _ => $"{Who}: {Action}.",
    };
}

/// <summary>Party currency was pooled onto one member or divided evenly across active members.</summary>
public sealed record CurrencyTransferFact(string Action, string Currency, decimal Total, string? Recipient = null) : PlayFact
{
    public override string Kind => "currency_transfer";

    public override string Describe() => Action == "pool"
        ? $"The party pools {N(Total)} {Currency.ToLowerInvariant()} onto {Recipient}."
        : $"The party divides {N(Total)} {Currency.ToLowerInvariant()} evenly among the active members.";
}

/// <summary>One or more characters are stranded/fallen at a dungeon cell awaiting rescue.</summary>
public sealed record StrandedFact(string Area, int X, int Y, IReadOnlyList<string> Names) : PlayFact
{
    public override string Kind => "stranded";

    public override string Describe() =>
        $"Stranded in {Area} at [{X}, {Y}]: {string.Join(", ", Names)}.";
}

/// <summary>A stranded character was recovered at their dungeon cell into the rescue party.</summary>
public sealed record RecoveredFact(string Who, string Area, int X, int Y) : PlayFact
{
    public override string Kind => "recovered";

    public override string Describe() =>
        $"The rescue party recovers {Who} in {Area} at [{X}, {Y}].";
}

/// <summary>Current view of an open town vault: stored items, carried items, and balances.</summary>
public sealed record VaultFact(
    string Text,
    IReadOnlyList<(int Number, string Name, bool Identified, bool Cursed)> StoredItems,
    IReadOnlyList<(int Member, string Who, int Place, string Name, bool Identified, bool Cursed)> CarriedItems,
    IReadOnlyDictionary<Definition, decimal> VaultBalances,
    IReadOnlyDictionary<Definition, decimal> PartyBalances) : PlayFact
{
    public override string Kind => "vault";

    public override string Describe()
    {
        string vaultCoins = VaultBalances.Count == 0
            ? ""
            : $" Vault balances: {string.Join(", ", VaultBalances.Select(b => $"{N(b.Value)} {b.Key.Name.ToLowerInvariant()}"))}.";
        string partyCoins = PartyBalances.Count == 0
            ? ""
            : $" Party balances: {string.Join(", ", PartyBalances.Select(b => $"{N(b.Value)} {b.Key.Name.ToLowerInvariant()}"))}.";
        string stored = StoredItems.Count == 0
            ? " Stored: (empty)."
            : $" Stored: {string.Join("  ", StoredItems.Select(item => $"[{item.Number}] {item.Name}"))}.";
        return $"{Text}{vaultCoins}{partyCoins}{stored} Commands: deposit <member> <place>, withdraw <slot> [member], deposit-coin <amount> [currency], withdraw-coin <amount> [currency], leave.";
    }
}

/// <summary>An item or currency amount moved into or out of the town vault.</summary>
public sealed record VaultTransferFact(string Action, string What, string? Who = null) : PlayFact
{
    public override string Kind => "vault_transfer";

    public override string Describe() => Action switch
    {
        "deposit" => Who is null ? $"Deposited {What} into the vault." : $"{Who} deposits {What} into the vault.",
        "withdraw" => Who is null ? $"Withdrew {What} from the vault." : $"{Who} withdraws {What} from the vault.",
        _ => $"{Action} {What}.",
    };
}

/// <summary>A pay (Who Pays) event succeeded or failed for a chosen member or the party.</summary>
public sealed record PayFact(string Who, bool Paid, string Summary) : PlayFact
{
    public override string Kind => "pay";

    public override string Describe() => Paid
        ? $"{Who} pays {Summary}."
        : $"{Who} cannot pay {Summary}.";
}

public sealed record EndedFact(string Text) : PlayFact
{
    public override string Kind => "ended";

    public override string Describe() => $"The adventure ends. {Text}";
}

public sealed record StatusFact(IReadOnlyList<string> Lines) : PlayFact
{
    public override string Kind => "status";

    public override string Describe() => string.Join(" | ", Lines);
}
