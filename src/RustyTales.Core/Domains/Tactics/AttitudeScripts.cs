using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>How scripts read and set how characters feel about each other: <c>attitude</c>, <c>threats</c>, <c>set_attitude</c> and <c>character(id).faction</c>.</summary>
internal static class AttitudeScripts
{
    private static readonly ScriptRecord Own = new(
        "CharacterAttitude",
        "An attitude a character has of its own, whatever its party and faction say.",
        [
            new("toward", ExprType.Text, "Whom it is toward: \"character:<id>\", \"party:<id>\", \"party\" (the player's) or \"faction:<id>\"."),
            new("attitude", ExprType.Text, "hostile, neutral or friendly."),
            new("reason", ExprType.Text, "Why, or null.", Nullable: true),
        ]);

    private static readonly DefinitionType SetAttitude = new(
        "set_attitude",
        "Gives a character an attitude of its own toward someone, which comes before what its party and faction say. It goes one way and is saved with the character.",
        [
            new("character", new TextKind(), true, "ID of the character whose attitude it is."),
            new("toward", new AttitudeTowardKind(), true, "Whom it is toward."),
            new("attitude", new EnumKind([.. Attitudes.Names, Attitudes.None]), true, "How it feels now; none forgets the attitude of its own, so its party and faction decide again."),
            new("reason", new TextKind(), false, "Why, for scripts and people to read."),
        ],
        """{ "op": "set_attitude", "character": "camp.patrol.anna", "toward": "party", "attitude": "neutral", "reason": "they freed her" }""");

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptQuery(new ScriptQuery(
            "attitude",
            "How the first character feels about the second: \"hostile\", \"neutral\" or \"friendly\". It goes one way. The first of these decides: its own attitude to that character, to the party they are in, or to their faction; friendly when both are in one party; in a turn-based fight, friendly to its own side and hostile to the other; what its faction says of theirs in the current area's tactics.factions. Without a faction on either side it is neutral.",
            [("character", ExprType.Text), ("toward", ExprType.Text)],
            new ScriptField("attitude", ExprType.Text, "hostile, neutral or friendly.", Scalar: true),
            (context, args) =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                return ScriptArg.Of(Attitudes.Name(Between(campaign, Known(campaign, "attitude", args[0].Text), Known(campaign, "attitude", args[1].Text))));
            }));
        domain.ScriptQuery(new ScriptQuery(
            "threats",
            "IDs of the characters this one can perceive who are hostile to it, whether or not it is hostile to them. On a tactical map: nearest first, by the sight and hearing of its body's behavior, or by line of sight without one. In a turn-based fight: everyone still fighting on another side who doesn't spare it. Anywhere else, none.",
            [("character", ExprType.Text)],
            new ScriptField("threats", ExprType.Text, "Character IDs.", List: true, Scalar: true),
            (context, args) =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                return ScriptArg.List(Threats(campaign, Known(campaign, "threats", args[0].Text)));
            }));
        domain.ScriptOperation(new ScriptOperation(SetAttitude, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            string id = json.GetProperty("character").GetString()!;
            Character who = campaign.Campaign.Characters.AllCharacters.Find(id) ?? throw new ScriptRefusedException($"set_attitude: no character has the ID '{id}'.");
            if (Attitudes.Set(who, json, self: null, other => campaign.Campaign.Characters.AllCharacters.Find(other)?.Name) is AttitudeSetFact set)
            {
                context.Emit(set);
            }
        }));
        domain.CharacterView(new CharacterView("faction", "CharacterFaction", "Whose side it is on, and the attitudes it has of its own.",
        [
            new(new("id", ExprType.Text, "Its faction: its own, else that of the tactics body it is in or of the party. Null when it has none.", Nullable: true), (context, id) =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                return FactionOf(campaign, Known(campaign, "character", id)) is string faction ? ScriptArg.Of(faction) : ScriptArg.Null;
            }),
            new(ScriptField.RecordOf("attitudes", Own, "The attitudes it has of its own.", list: true), (context, id) =>
                ScriptArg.Records(Known(CampaignContext.Of(context), "character", id).Attitudes.Select(own => (IReadOnlyList<(string, ScriptArg)>)
                [
                    ("toward", ScriptArg.Of(own.Key)),
                    ("attitude", ScriptArg.Of(Attitudes.Name(own.Value.Attitude))),
                    ("reason", own.Value.Reason is string reason ? ScriptArg.Of(reason) : ScriptArg.Null),
                ]))),
        ], (_, _) => true));
        domain.Fact("attitude_set", "A character's own attitude to someone was set or forgotten.");
    }

    private static Character Known(CampaignContext campaign, string asked, string id) =>
        campaign.Campaign.Characters.AllCharacters.Find(id) ?? throw new ScriptValueException($"{asked}(\"{id}\"): no character has that ID");

    /// <summary>How <paramref name="who"/> feels about <paramref name="about"/>, wherever they are.</summary>
    internal static Attitude Between(CampaignContext campaign, Character who, Character about)
    {
        IReadOnlyList<Character> party = campaign.Campaign.Party;
        string? faction = FactionOf(campaign, about);
        if (Attitudes.Personal(who, about, party.Contains(about), faction) is Attitude own)
        {
            return own;
        }

        if (who == about || (who.Party is not null && who.Party == about.Party))
        {
            return Attitude.Friendly;
        }

        if (Fighters(campaign, who, about) is (Combatant fighter, Combatant other))
        {
            return fighter.Side == other.Side ? Attitude.Friendly : Attitude.Hostile;
        }

        if (faction is null || FactionOf(campaign, who) is not string mine)
        {
            return Attitude.Neutral;
        }

        return TacticsArea.Find(campaign.Definitions, campaign.Campaign.Area.QualifiedId) is TacticsArea setup ? setup.FactionAttitude(mine, faction)
            : mine == faction ? Attitude.Friendly
            : Attitude.Neutral;
    }

    private static (Combatant Who, Combatant About)? Fighters(CampaignContext campaign, Character who, Character about) =>
        campaign.Runner.Fights.ActiveCombatRunner is CombatRunner fight && fight.CombatantById(who.Id) is Combatant fighter && fight.CombatantById(about.Id) is Combatant other
            ? (fighter, other)
            : null;

    /// <summary>The faction <paramref name="character"/> is of: its own, else its tactics body's or the party's, or null.</summary>
    internal static string? FactionOf(CampaignContext campaign, Character character)
    {
        if (character.Faction is string own)
        {
            return own;
        }

        TacticsState? tactics = TacticsDomain.Find(campaign.State);
        if (campaign.Campaign.Party.Contains(character))
        {
            return TacticsArea.Find(campaign.Definitions, campaign.Campaign.Area.QualifiedId)?.Party?.Faction ?? Attitudes.PartyFaction;
        }

        foreach ((string area, SortedDictionary<string, TacticalBody> bodies) in tactics?.Areas ?? [])
        {
            if (bodies.Values.FirstOrDefault(body => body.Members.ContainsValue(character.Id)) is TacticalBody body)
            {
                return TacticsArea.Find(campaign.Definitions, area)?.ResolvePlacement(body.Id, tactics, campaign.Campaign)?.Faction;
            }
        }

        return null;
    }

    private static IEnumerable<string> Threats(CampaignContext campaign, Character who)
    {
        if (campaign.Runner.Fights.ActiveCombatRunner is CombatRunner fight && fight.CombatantById(who.Id) is Combatant)
        {
            return fight.Fighters
                .Where(other => !other.Defeated && other.Character != who && Between(campaign, other.Character, who) == Attitude.Hostile)
                .Select(other => other.Character.Id)
                .ToList();
        }

        TacticalWorld? world = TacticsDomain.Find(campaign.State) is TacticsState tactics
            ? TacticalWorld.OpenReadOnly(campaign, tactics.Now(campaign.Campaign.Clock))
            : null;
        return world?.ActorById(who.Id) is TacticalWorld.Actor actor ? world.Threats(actor) : [];
    }
}
