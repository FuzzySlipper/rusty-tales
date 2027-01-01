using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The campaign's turn fights, saved: how many it has started (each draws its
/// dice from its own scope) and the one waiting for a command, if any.
/// </summary>
public sealed class CampaignFights
{
    public long Sequence { get; set; }

    public PendingCombatState? Pending { get; set; }
}

/// <summary>
/// Turn fights in a campaign: the combat event kind, starting a fight from it
/// or from a rest ambush, the waiting fight's typed commands over
/// <see cref="Fights"/>, and finishing it. The fight itself is
/// <see cref="Combat.CombatRunner"/>'s.
/// </summary>
public sealed class CombatDomain : ITalesDomain
{
    /// <summary>The campaign's fights, saved.</summary>
    public static FightSection Section { get; } = new();

    /// <summary>The combat event kind.</summary>
    public static DefinitionType Kind { get; } = new(
        "combat",
        "Fights an encounter with the ruleset's combat loop. The party keeps the damage it takes.",
        [
            new("encounter", new ReferenceKind("encounter"), false, "Who the party fights: characters made for this fight, who are gone after it. Needed unless against says who."),
            new("against", new ListKind(new TextKind()), false, "IDs of characters and parties already in the campaign whom the party fights, alone or beside the encounter's. They fight as themselves: afterwards they are where they were, with the wounds they took, and whoever fell lies there with their belongings. Whoever is down already stays out of it."),
            new("combat", new ReferenceKind("combat"), false, "The combat definition; needed only when the module set has more than one."),
            new("party_start", new ListKind(new IntegerKind(), 2), false, "On a combat field, the party's starting cell [x, y]; members deploy outward from it. Without it, the combat definition chooses the party's edge."),
            new("enemies_start", new ListKind(new IntegerKind(), 2), false, "On a combat field, the enemies' starting cell [x, y]; members deploy outward from it. Without it, the combat definition chooses the characters' edge."),
            new("surprise", new EnumKind(["party", "enemies"]), false, "The side that starts surprised, instead of rolling the combat definition's surprise; one round unless surprise_rounds says otherwise."),
            new("surprise_rounds", new IntegerKind(), false, "How many rounds the side named by surprise loses; at least 1."),
            new("on_win", new ReferenceKind("event"), false, "The event after a win."),
            new("on_lose", new ReferenceKind("event"), false, "The event after a loss; without it, the adventure ends."),
            new("on_draw", new ReferenceKind("event"), false, "The event when neither side wins within the combat's round limit; without it, the chain ends and play goes on. A fight in which everyone falls is lost."),
            new("on_flee", new ReferenceKind("event"), false, "The event after either side flees, whether by a flee action, a flee rule or (when flee_on_draw is true) the round limit."),
            new("on_surrender", new ReferenceKind("event"), false, "The event after either side surrenders; without it, an enemy surrender falls back to on_win and a party surrender ends the chain."),
            new("flee_on_draw", new BooleanKind(), false, "Treat an undecided fight at its round limit as a flee outcome and use on_flee."),
            new("defer_loot", new BooleanKind(), false, "If true, encounter and defeated-character loot_table drops are deferred instead of awarded immediately on win, so a downstream treasure event with from_combat: true (such as a trapped chest) claims them."),
            new("member", new MemberSelectorKind(AllowChoose: false, AllowSelected: true), false, "Optional single 1-based party member slot or \"selected\" participating alone on side 0 (for solo duels)."),
            new("party_members", new ListKind(new IntegerKind()), false, "Optional list of 1-based party member slots participating on side 0 (for subset fights)."),
            new("include_companions", new BooleanKind(), false, "Whether temporary companions join side 0 (defaults to true for full-party fights and false for solo/subset duels)."),
            new("non_lethal", new BooleanKind(), false, "If true, losing this fight does not wipe the party or end the campaign; fallen party participants are restored to 1 HP after combat."),
            new("mirror", new BooleanKind(), false, "If true, spawns temporary mirror duplicates of the side-0 party participants as side-1 opponents."),
            new("tag", new TextKind(), false, "Optional caller-defined tag passed through to combat.ended."),
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "guards", "kind": "combat", "encounter": "classic:crypt_guard", "music": "crypt-art:battle", "on_win": "loot" }""");

    public string Id => "combat";

    public string Description => "Turn fights in a campaign: starting, waiting on and finishing them.";

    /// <summary>The campaign's fights.</summary>
    public static CampaignFights StateOf(DomainState state) => state.Get(Section);

    /// <summary>The campaign's fights, or null when the module set leaves this domain out.</summary>
    public static CampaignFights? Find(DomainState state) => state.Find(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain: without it nothing may start a turn fight.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.Kind(new DefinitionKind("event", Kind, Run));
        domain.SetCheck("event.combat", Check);
        domain.MovementStep(new MovementStep(MovementPhase.Encounters, "combat.wandering", static (context, move) =>
        {
            if (!move.IsParty || !move.HasTravelStep || move.SuppressEncounters)
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (campaign.Campaign.Ended || campaign.Runner.IsAwaitingInput())
            {
                return MovementOutcome.Stop;
            }

            campaign.Runner.Wandering.RollWandering(context.Dice, campaign.FactSink);
            return MovementOutcome.Continue;
        }));
    }

    private static IDefinition? Run(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Fights.Fight((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        void Error(Definition definition, string rule, string path, string message)
        {
            (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic(rule, message, module, file, jsonPath));
        }

        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Kind.Name))
        {
            if (!PartyDomain.IsIn(rules.Domains))
            {
                Error(definition, "event.combat", "$.kind", "A turn fight puts the party against the encounter, and this module set has no party domain; add it, or fight in a domain of the module's own.");
                continue;
            }

            Definition? combat = null;
            rules.References.TryGetValue((definition, "$.encounter"), out Definition? encounter);
            bool hasMirror = definition.Json.TryGetProperty("mirror", out JsonElement mirrorEl) && mirrorEl.ValueKind == JsonValueKind.True;
            if (!hasMirror && (definition.Json.TryGetProperty("against", out JsonElement against) ? against.GetArrayLength() == 0 : !definition.Json.TryGetProperty("encounter", out _)))
            {
                Error(definition, "event.combat", "$", "A fight needs an encounter, mirror: true, or against with the ID of at least one character or party.");
            }

            if (definition.Json.TryGetProperty("combat", out _))
            {
                rules.References.TryGetValue((definition, "$.combat"), out combat);
            }
            else
            {
                List<Definition> combats = rules.OfType(DefinitionTypes.Combat).ToList();
                if (combats.Count != 1)
                {
                    Error(definition, "event.combat", "$", combats.Count == 0
                        ? "There is no combat definition in the module set to fight with."
                        : "The module set has more than one combat definition; name one with \"combat\".");
                }
                else
                {
                    combat = combats[0];
                }
            }

            if (definition.Json.TryGetProperty("surprise_rounds", out JsonElement rounds) && rounds.GetInt32() < 1)
            {
                Error(definition, "event.combat-surprise", "$.surprise_rounds", "surprise_rounds must be at least 1.");
            }

            if (!definition.Json.TryGetProperty("surprise", out _) && definition.Json.TryGetProperty("surprise_rounds", out _))
            {
                Error(definition, "event.combat-surprise", "$.surprise_rounds", "surprise_rounds needs surprise to name party or enemies.");
            }

            foreach (string path in new[] { "$.party_start", "$.enemies_start" })
            {
                if (!definition.Json.TryGetProperty(path[2..], out JsonElement start))
                {
                    continue;
                }

                if (combat is null || !combat.Json.TryGetProperty("field", out JsonElement field))
                {
                    Error(definition, "event.combat-placement", path, "A starting cell needs the selected combat definition to have a field.");
                    continue;
                }

                int x = start[0].GetInt32();
                int y = start[1].GetInt32();
                int width = field.GetProperty("width").GetInt32();
                int height = field.GetProperty("height").GetInt32();
                if (x < 0 || y < 0 || x >= width || y >= height)
                {
                    Error(definition, "event.combat-placement", path, $"Starting cell [{x}, {y}] is outside the combat field's {width} by {height} cells.");
                }
                else if (encounter is not null && !CombatField.Of(rules, combat, encounter)!.Passable(new Cell(x, y)))
                {
                    Error(definition, "event.combat-placement", path, $"Starting cell [{x}, {y}] is impassable in encounter '{encounter.Name}'. Choose an open or passable terrain cell.");
                }
            }
    
        }
    }

    /// <summary>The <c>combat</c> save section: <c>{ "sequence": n, "pending"?: {...} }</c>.</summary>
    public sealed class FightSection : StateSection<CampaignFights>
    {
        public override string Id => "combat";

        public override int Version => 4;

        public override CampaignFights Create() => new();

        public override void Write(Utf8JsonWriter writer, CampaignFights state)
        {
            writer.WriteNumber("sequence", state.Sequence);
            if (state.Pending is PendingCombatState pending)
            {
                FightSave.Write(writer, pending);
            }
        }

        public override CampaignFights Read(JsonElement json, StateReadContext context) => new FightSave(context).Read(json);
    }
}
