using System.Globalization;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Campaigns;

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

public sealed record MediaFact(Definition? Picture, Definition? Sound, Definition? Music, bool ClearPicture = false) : PlayFact
{
    public override string Kind => "media";

    public override string Describe() => string.Join(" ", new[]
    {
        ClearPicture ? "[picture cleared]" : Picture is null ? null : $"[picture {Picture.QualifiedId}]",
        Sound is null ? null : $"[sound {Sound.QualifiedId}]",
        Music is null ? null : $"[music {Music.QualifiedId}]",
    }.Where(part => part is not null));
}

/// <summary>One-shot sound or sound_bank triggered directly by a module script (<c>op({ op: "play_sound", ... })</c>).</summary>
public sealed record ScriptSoundCueFact(
    string SoundId,
    string Bus,
    double Volume,
    double Pitch,
    double? X,
    double? Y,
    double? Z,
    double Range) : PlayFact
{
    public override string Kind => "sound_cue";

    public override string Describe() => X.HasValue && Y.HasValue
        ? $"[sound {SoundId} @{X.Value:0.##},{Y.Value:0.##}]"
        : $"[sound {SoundId}]";
}

/// <summary>A one-shot camera cue from a module script (<c>op({ op: "camera_cue", ... })</c>): presentation plays it and nothing else reads it.</summary>
public sealed record ScriptCameraCueFact(string Cue, double Strength, double DurationSec) : PlayFact
{
    public override string Kind => "camera_cue";

    public override string Describe() => $"[camera {Cue} {Strength:0.##} for {DurationSec:0.##}s]";
}

/// <summary>One-shot FX definition spawned directly in the active area by a module script (<c>op({ op: "spawn_fx", ... })</c>).</summary>
public sealed record ScriptFxCueFact(
    string AreaId,
    string FxId,
    double? X,
    double? Y,
    double? Z,
    double DurationSec,
    double DecalDurationSec) : PlayFact
{
    public override string Kind => "fx_cue";

    public override string Describe() => X.HasValue && Y.HasValue
        ? $"[fx {FxId} @{X.Value:0.##},{Y.Value:0.##}]"
        : $"[fx {FxId}]";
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
public sealed record SceneCheckFact(int Member, string Who, string Check, CheckResult Result, bool Silent = false) : PlayFact
{
    public override string Kind => "check";

    public override bool TraceOnly => Silent;

    public override string Describe() =>
        $"{Who} rolls {Check} (member {Member}): {N(Result.Roll)} + {N(Result.Bonus)} + {N(Result.Modifier)} = {N(Result.Total)}, needs {N(Result.Target)}: {Result.Tier}.";
}

/// <summary>Damage applied by an authored noncombat effect.</summary>
public sealed record SceneDamageFact(int Member, string Who, Definition Track, decimal Amount, decimal Left, string? DamageType = null, bool Silent = false) : PlayFact
{
    public override string Kind => "damage";

    public override bool TraceOnly => Silent;

    public override string Describe() => DamageType is null
        ? $"{Who} loses {N(Amount)} {Track.Name.ToLowerInvariant()} ({N(Left)} left)."
        : $"{Who} loses {N(Amount)} {Track.Name.ToLowerInvariant()} ({DamageType}, {N(Left)} left).";
}

/// <summary>Healing applied by an authored noncombat effect.</summary>
public sealed record SceneHealFact(int Member, string Who, Definition Track, decimal Amount, decimal Now, bool Silent = false) : PlayFact
{
    public override string Kind => "heal";

    public override bool TraceOnly => Silent;

    public override string Describe() =>
        $"{Who} regains {N(Amount)} {Track.Name.ToLowerInvariant()} ({N(Now)}).";
}

/// <summary>A condition applied or removed by an authored noncombat effect.</summary>
public sealed record SceneConditionFact(int Member, string Who, string Condition, bool Applied, bool Silent = false) : PlayFact
{
    public override string Kind => Applied ? "condition_applied" : "condition_ended";

    public override bool TraceOnly => Silent;

    public override string Describe() => Applied
        ? $"{Who} is {Condition}."
        : $"{Who} is no longer {Condition}.";
}

/// <summary>A set_palette operation repainted a party member's figure: the colours its look now paints, by zone.</summary>
public sealed record ScenePaletteSetFact(int Member, string Who, IReadOnlyDictionary<string, string> Palette, bool Silent = false) : PlayFact
{
    public override string Kind => "palette_set";

    public override bool TraceOnly => Silent;

    public override string Describe() => Palette.Count == 0
        ? $"{Who} wears the figure's own colours."
        : $"{Who} is painted {string.Join(", ", Palette.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key} {pair.Value}"))}.";
}

/// <summary>A permanent stat, attribute, track maximum or age mutation applied outside combat.</summary>
public sealed record SceneStatAlteredFact(int Member, string Who, string Stat, decimal Delta, decimal After, bool Silent = false) : PlayFact
{
    public override string Kind => "stat_altered";

    public override bool TraceOnly => Silent;

    public override string Describe() =>
        $"{Who}'s {Stat} changes by {(Delta >= 0 ? "+" : "")}{N(Delta)} (now {N(After)}).";
}

/// <summary>An immediate practice-based skill improvement earned during exploration.</summary>
public sealed record SkillImprovedFact(int Member, string Who, string Skill, decimal Amount, decimal Total, bool Silent = false) : PlayFact
{
    public override string Kind => "skill_improved";

    public override bool TraceOnly => Silent;

    public override string Describe() =>
        $"{Who}'s {Skill} improves by +{N(Amount)} (now {N(Total)})!";
}

/// <summary>Someone died outside a turn-based fight, or was brought back.</summary>
public sealed record SceneDeathFact(int Member, string Who, bool Revived, bool Silent = false) : PlayFact
{
    public override string Kind => Revived ? "revived" : "died";

    public override bool TraceOnly => Silent;

    public override string Describe() => Revived ? $"{Who} is alive again." : $"{Who} dies.";
}

/// <summary>A permanent level change (such as level drain) applied outside combat.</summary>
public sealed record SceneLevelAlteredFact(int Member, string Who, int Delta, int NewLevel, bool Silent = false) : PlayFact
{
    public override string Kind => "level_altered";

    public override bool TraceOnly => Silent;

    public override string Describe() => Delta < 0
        ? $"{Who} loses {-Delta} level{(-Delta == 1 ? "" : "s")} (now level {NewLevel})."
        : $"{Who} gains {Delta} level{(Delta == 1 ? "" : "s")} (now level {NewLevel}).";
}

/// <summary>Someone called up characters outside a turn-based fight.</summary>
public sealed record SceneSummonFact(string Who, string Template, int Count, IReadOnlyList<string> SpawnedNames) : PlayFact
{
    public override string Kind => "summon";

    public override string Describe() => new Combat.SummonFact(Who, Template, Count, SpawnedNames).Describe();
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

/// <summary>A typed-answer or bound-input prompt waiting for <c>answer &lt;value&gt;</c> (or <c>cancel</c> when allowed). Never leaks accepted answers.</summary>
public sealed record PromptFact(
    string Text,
    bool AllowCancel,
    string InputMode = "match",
    int? Min = null,
    int? Max = null,
    int? MaxLength = null,
    string? DefaultValue = null) : PlayFact
{
    public override string Kind => "prompt";

    public override (string Key, object Value)? Details => InputMode == "match"
        ? null
        : ("prompt", new
        {
            mode = InputMode,
            allow_cancel = AllowCancel,
            min = Min,
            max = Max,
            max_length = MaxLength,
            @default = DefaultValue,
        });

    public override string Describe()
    {
        string hint = InputMode switch
        {
            "number" => Min is int lo && Max is int hi
                ? $"answer <number> ({lo}..{hi})"
                : Min is int loOnly
                    ? $"answer <number> (>= {loOnly})"
                    : Max is int hiOnly
                        ? $"answer <number> (<= {hiOnly})"
                        : "answer <number>",
            _ => "answer <text>",
        };
        return AllowCancel ? $"{Text} ({hint}, or cancel)" : $"{Text} ({hint})";
    }
}

/// <summary>The player's typed answer or cancellation of a waiting prompt.</summary>
public sealed record AnsweredFact(string Answer, bool Matched, bool Cancelled = false) : PlayFact
{
    public override string Kind => "answered";

    public override string Describe() => Cancelled
        ? "The party steps back from the prompt."
        : $"The party answers \"{Answer}\".";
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

    /// <summary>ID of whoever made it; <paramref name="Member"/> is 0 for someone outside the player's party.</summary>
    public required string Character { get; init; }

    public override string Describe() => Succeeded
        ? $"{Who} crafts {RecipeName}: {Summary}"
        : $"{Who} fails to craft {RecipeName}: {Summary}";
}

public sealed record ChoseFact(int Number, string Label) : PlayFact
{
    public override string Kind => "chose";

    public override string Describe() => $"The party chooses {Number}: {Label}.";
}

public sealed record VariableFact(string Variable, Kernel.Expressions.Value Value) : PlayFact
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
public sealed record ItemIdentifiedFact(string Who, Definition Item, string? UnknownName, string? DisplayName = null, bool Silent = false) : PlayFact
{
    public override string Kind => "item_identified";

    public override bool TraceOnly => Silent;

    public override string Describe()
    {
        string revealed = DisplayName ?? Item.Name;
        return UnknownName is null
            ? $"{Who} identifies {revealed}."
            : $"{Who} identifies {UnknownName} as {revealed}.";
    }
}

/// <summary>A curse was lifted from a carried or equipped item copy.</summary>
public sealed record ItemUncursedFact(string Who, Definition Item, string? DisplayName = null, bool Silent = false) : PlayFact
{
    public override string Kind => "item_uncursed";

    public override bool TraceOnly => Silent;

    public override string Describe() => $"{Who}'s {DisplayName ?? Item.Name} is uncursed.";
}

/// <summary>An item copy's state changed through set_item_state.</summary>
public sealed record ItemStateFact(string Who, string Item, string State, Value Value, bool Silent = false) : PlayFact
{
    public override string Kind => "item_state";

    public override bool TraceOnly => Silent;

    public override string Describe() => $"{Who}'s {Item}: {State} is now {Value}.";

    public override (string Key, object Value)? Details => ("itemState", new { who = Who, item = Item, state = State, value = Value.ToString() });
}

/// <summary>A charged or decaying item was spent or decayed into another item.</summary>
public sealed record ItemDecayFact(string Who, Definition From, Definition? To, bool Silent = false) : PlayFact
{
    public override string Kind => "item_decay";

    public override bool TraceOnly => Silent;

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
public sealed record TradeFact(bool Bought, string Item, Definition Currency, decimal Amount) : PlayFact
{
    public override string Kind => Bought ? "bought" : "sold";

    public override string Describe() => $"The party {(Bought ? "buys" : "sells")} {Item} for {N(Amount)} {Currency.Name.ToLowerInvariant()}.";
}

/// <summary>Someone joined a party or left it, which now has <paramref name="Members"/> members.</summary>
/// <param name="Definition">The character's definition, or null for one a player made.</param>
/// <param name="PartyName">What the party is called, or null for the player's.</param>
public sealed record PartyFact(bool Joined, string Character, Definition? Definition, string Name, int Members, string Party, string? PartyName) : PlayFact
{
    public override string Kind => Joined ? "joined" : "left";

    public override string Describe() => $"{Name} {(Joined ? "joins" : "leaves")} {PartyName ?? "the party"} ({Members} member{(Members == 1 ? "" : "s")}).";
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
    Surrendered,
}

/// <summary>
/// One combatant as the fight began: its side (0 is the party), the character or
/// class it is, and its value on the combat's track (its maximum when the
/// ruleset gives one).
/// </summary>
public sealed record FightMember(
    string Name,
    int Side,
    Definition? Template,
    Definition? Class,
    decimal Start,
    decimal? Max,
    Combat.Cell? Position = null,
    string? Id = null);

/// <summary>A fight: who took part, what happened in order, and how it ended.</summary>
/// <param name="Track">The combat's track (usually hit points) that <see cref="FightMember"/> values are on.</param>
/// <param name="Ending">The finished combat as the live owner last observed it.</param>
/// <param name="Combat">The fight's setup: event, encounter, combat definition and participants.</param>
public sealed record FightFact(string Encounter, Definition Track, IReadOnlyList<FightMember> Members, IReadOnlyList<CombatFact> Facts, FightOutcome Outcome, int? FledSide, CombatObservation Ending, PendingCombatState Combat, int? SurrenderedSide = null) : PlayFact
{
    public override string Kind => "combat";

    public override string Describe() => Outcome switch
    {
        FightOutcome.Won => $"Combat with {Encounter}: the party wins.",
        FightOutcome.Lost => $"Combat with {Encounter}: the party loses.",
        FightOutcome.Fled when FledSide == 0 => $"Combat with {Encounter}: the party flees.",
        FightOutcome.Fled when FledSide == 1 => $"Combat with {Encounter}: the enemies flee.",
        FightOutcome.Fled => $"Combat with {Encounter}: the fight ends by flight.",
        FightOutcome.Surrendered when SurrenderedSide == 0 => $"Combat with {Encounter}: the party surrenders.",
        FightOutcome.Surrendered when SurrenderedSide == 1 => $"Combat with {Encounter}: the enemies surrender.",
        FightOutcome.Surrendered => $"Combat with {Encounter}: the fight ends by surrender.",
        _ => $"Combat with {Encounter}: neither side wins before the round limit.",
    };
}

/// <summary>Experience a party earned, and each character's share.</summary>
/// <param name="Shares">Each share, forfeited when the character called on a former class this adventure.</param>
/// <param name="Party">What the party is called, or null for the player's.</param>
public sealed record ExperienceFact(IReadOnlyList<(string Who, decimal Amount, bool Forfeited)> Shares, string? Party = null) : PlayFact
{
    public override string Kind => "experience";

    public override string Describe() => Shares.Count == 0
        ? "No one is standing to share the experience."
        : $"{(Party is null ? "Experience" : $"Experience for {Party}")}: {string.Join(", ", Shares.Select(share => $"{share.Who} {N(share.Amount)}{(share.Forfeited ? " (forfeited: called on a former class)" : "")}"))}.";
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
