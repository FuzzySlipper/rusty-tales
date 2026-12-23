using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>One selectable option offered by an interactive <c>advancement.step</c> hook.</summary>
public sealed record PendingAdvancementOption(string Id, string Label, string? Description = null);

/// <summary>One queued gained level waiting for <c>advancement.step</c> after the active step completes.</summary>
public sealed record PendingAdvancementTarget(string CharacterId, string ClassId, int Level, int ClassLevel, bool Trained);

/// <summary>An active interactive <c>advancement.step</c> prompt persisted across saves until answered.</summary>
public sealed class PendingAdvancementState
{
    public required string CharacterId { get; init; }

    public required string ClassId { get; init; }

    public required int Level { get; init; }

    public required int ClassLevel { get; init; }

    public required bool Trained { get; init; }

    public required string Step { get; set; }

    public required string Prompt { get; set; }

    public bool AllowCancel { get; set; }

    public List<PendingAdvancementOption> Options { get; } = [];

    public Dictionary<string, string> Choices { get; } = new(StringComparer.Ordinal);

    public List<PendingAdvancementTarget> Remaining { get; } = [];
}

/// <summary>
/// The campaign's characters and parties, whom of them the player controls, and the member a scene or payment last chose.
/// </summary>
public sealed class CampaignParty
{
    public CampaignParty()
    {
        PlayerParty = AllCharacters.AddParty(Ids.Numbered("party"), "The party");
        Members = PlayerParty.Members;
    }

    /// <summary>All campaign characters, in a party or not, and every party.</summary>
    public CharacterCollection AllCharacters { get; } = new();

    /// <summary>Identity allocation for the lifetime of this campaign.</summary>
    public CharacterIds Ids => AllCharacters.Ids;

    /// <summary>The player's party, or null in a campaign whose player is one character (<see cref="PlayAlone"/>).</summary>
    public CharacterParty? PlayerParty { get; private set; }

    /// <summary>The player's party's ID, or "" when the player has none. Its stash keeps this ID as members change.</summary>
    public string Id => PlayerParty?.Id ?? "";

    /// <summary>The characters the player controls, in order: their party's members, or the one character they play.</summary>
    public CharacterList Members { get; private set; }

    /// <summary>The characters who wait at the campaign's tavern for the player's party to take them along, whoever has waited longest first.</summary>
    public IReadOnlyList<Character> Roster => WhoWait(Waiting.Tavern);

    /// <summary>The characters a wiped party left where they fell, whoever has waited longest first; each one's own position says where.</summary>
    public IReadOnlyList<Character> Stranded => WhoWait(Waiting.Rescue);

    // Whoever has begun to wait, in that order. Someone who has joined a party or is gone since stays listed but no longer counts.
    private readonly List<string> _waiting = [];

    /// <summary>Everyone who waits for the player's party, whoever has waited longest first.</summary>
    internal IEnumerable<Character> AllWaiting => _waiting.Select(AllCharacters.Find).OfType<Character>().Where(character => character.Waits != Waiting.No);

    private List<Character> WhoWait(Waiting how) => [.. AllWaiting.Where(character => character.Waits == how)];

    /// <summary>Has <paramref name="character"/>, who is in no party, wait for the player's party, adding a new one to the campaign.</summary>
    public void Wait(Character character, Waiting how)
    {
        AllCharacters.Add(character);
        character.Party?.Members.Remove(character);
        character.Waits = how;
        _waiting.Remove(character.Id);
        _waiting.Add(character.Id);
    }

    /// <summary>The player has one character and no party. For a campaign that has neither yet.</summary>
    internal void PlayAlone()
    {
        AllCharacters.Remove(PlayerParty!);
        PlayerParty = null;
        Members = new CharacterList(AllCharacters);
    }

    /// <summary>Gives the player's party the ID it was saved with.</summary>
    internal void RestoreId(string id)
    {
        AllCharacters.Remove(PlayerParty!);
        PlayerParty = AllCharacters.AddParty(id, PlayerParty!.Name);
        Members = PlayerParty.Members;
    }

    /// <summary>The character a scene or payment last chose, if any.</summary>
    public string? SelectedId { get; set; }

    /// <summary>An active interactive <c>advancement.step</c> choice waiting for the player, if any.</summary>
    public PendingAdvancementState? PendingAdvancement { get; set; }

    /// <summary>The selected character's current 1-based party position.</summary>
    public int? Selected
    {
        get
        {
            int index = Members.FindIndex(character => character.Id == SelectedId);
            return index < 0 ? null : index + 1;
        }
        set => SelectedId = value is int member && member >= 1 && member <= Members.Count ? Members[member - 1].Id : null;
    }
}

/// <summary>
/// The party and its characters. A module set that leaves it out plays with
/// no party: a single avatar or a world of its own keeps its own state.
/// </summary>
public sealed class PartyDomain : ITalesDomain
{
    /// <summary>The campaign's characters, saved.</summary>
    public static PartySection Section { get; } = new();

    /// <summary>How long each character stays, and whom they came for.</summary>
    public static TemporaryCapability Temporary { get; } = new();

    /// <summary>The join event kind: a character joins the party.</summary>
    public static DefinitionType Join { get; } = new(
        "join",
        "Adds the character a definition describes to a party: whoever waits at the tavern, else the one person it is, wherever they are, with everything they have. Whoever is in another party leaves it. The player's party takes people up to its campaign maximum; one already present is refused.",
        [new("character", new ReferenceKind("character"), true, "The character."), new("party", new TextKind(), false, "ID of the party. Without it, the player's."), EventTypes.Next, new("on_refused", new ReferenceKind("event"), false, "Fallback when the party is full or the character already present; without it the chain ends.")],
        """{ "type": "event", "id": "recruit", "kind": "join", "character": "guide", "next": "gate", "on_refused": "gate" }""");

    /// <summary>The dismiss event kind: a character leaves the party.</summary>
    public static DefinitionType Dismiss { get; } = new(
        "dismiss",
        "Takes a character out of a party. From the player's, they go back to where they live, or to no map, and the party cannot fall below its campaign minimum. From another party, they stay standing where it is.",
        [new("character", new ReferenceKind("character"), true, "The character to remove; player characters are unaffected."), new("party", new TextKind(), false, "ID of the party. Without it, the player's."), EventTypes.Next, new("on_refused", new ReferenceKind("event"), false, "Fallback when absent or at the minimum; without it the chain ends.")],
        """{ "type": "event", "id": "dismiss_guide", "kind": "dismiss", "character": "guide", "next": "gate" }""");

    /// <summary>The experience event kind: the party is awarded experience.</summary>
    public static DefinitionType Experience { get; } = new(
        "experience",
        "Awards experience to the player's party or to anyone else, as for a quest done or a puzzle solved. The player's characters gain the levels it reaches that need no choice, and the others wait for a level command; everyone else takes theirs as progression.plan in their definition has them, and only those with progression take a share.",
        [
            new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), true, "Experience awarded, for example \"500\"; split as fights' awards are (see the advancement's experience_to) unless each is true."),
            new("each", new BooleanKind(), false, "If true, every character gets the whole amount. Without it, the amount is shared."),
            new("to", new ListKind(new TextKind()), false, "Whom it is for: the IDs of characters, and of parties for everyone in them, the player's or not. Without it, the player's party."),
            new("text", new TextKind(), false, "What the party sees first."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "quest_done", "kind": "experience", "amount": "500", "text": "The abbot thanks you.", "next": "abbey" }""");

    /// <summary>The milestone event kind: a ruleset milestone for one member or all.</summary>
    public static DefinitionType Milestone { get; } = new(
        "milestone",
        "Applies a ruleset milestone to one party member, every member, or anyone else. Choices are data, so Fate swaps, raises and new stunts use the same campaign hook.",
        [
            new("text", new TextKind(), true, "What the party sees first."),
            new("member", new IntegerKind(), false, "Party member number; omit to apply the milestone to every member."),
            new("to", new ListKind(new TextKind()), false, "Whom it is for: the IDs of characters, and of parties for everyone in them, the player's or not. Without it, member or the player's party."),
            new("raises", new MapKind(new StatKind(false), new IntegerKind()), false, "Skills to raise; the configured milestone amount is used."),
            new("swaps", new ListKind(new ObjectKind([
                new("from", new StatKind(false), true, "Skill to give up."),
                new("to", new StatKind(false), true, "Skill to receive the rating."),
            ])), false, "Pairs of skills whose ratings are exchanged."),
            new("features", new ListKind(new ReferenceKind("feature")), false, "New features, such as Fate stunts."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "milestone", "kind": "milestone", "text": "The journey changes you.", "member": 1, "raises": { "craft": 1 }, "features": ["rules:stunt"], "next": "road" }""");

    /// <summary>The improve event kind: marked-skill improvement checks.</summary>
    public static DefinitionType Improve { get; } = new(
        "improve",
        "Runs the ruleset's marked-skill improvement checks for one party member, every member, or anyone else.",
        [
            new("text", new TextKind(), true, "What the party sees first."),
            new("member", new IntegerKind(), false, "Party member number; omit to improve every member."),
            new("to", new ListKind(new TextKind()), false, "Whom it is for: the IDs of characters, and of parties for everyone in them, the player's or not. Without it, member or the player's party."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "study", "kind": "improve", "text": "You reflect on what you learned.", "next": "road" }""");

    /// <summary>The change_class event kind: out-of-training class change.</summary>
    public static DefinitionType ChangeClass { get; } = new(
        "change_class",
        "Changes one party member's (or every member's) class outside a training event, resetting level/XP and firing advancement.class_change_check and advancement.class_changed.",
        [
            new("class", new ReferenceKind("class"), true, "Target class definition."),
            new("member", new IntegerKind(), false, "Party member number; omit to change every member's class."),
            new("text", new TextKind(), false, "Optional narration emitted first."),
            new("keep_hp", new BooleanKind(), false, "Whether to retain the current level-track maximum (defaults to advancement.reclass.keep_hp or true)."),
            new("keep_spells", new BooleanKind(), false, "Whether to retain known spells (defaults to advancement.reclass.keep_spells or true)."),
            new("reset_xp", new BooleanKind(), false, "Whether to reset experience to 0 (default true)."),
            new("force_unequip_cursed", new BooleanKind(), false, "If true, unequips forbidden cursed items instead of refusing (default false)."),
            new("unequip_all_non_cursed", new BooleanKind(), false, "If true, unequips all non-cursed equipped items into the pack while leaving cursed items equipped (defaults to advancement.reclass.unequip_all_non_cursed or false)."),
            new("bypass_requirements", new BooleanKind(), false, "If true, skips race/attribute/reclass.when checks (hooks still run)."),
            new("features", new ListKind(new ReferenceKind("feature")), false, "Optional level-1 feature choices required by the target class."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "retrain", "kind": "change_class", "member": 1, "class": "rules:mage", "next": "camp" }""");

    public string Id => "party";

    public string Description => "The party and its characters: who is in it, in what order, who waits outside it, and their advancement.";

    /// <summary>The campaign's characters.</summary>
    public static CampaignParty StateOf(DomainState state) => state.Get(Section);

    /// <summary>The campaign's characters, or null when the module set leaves this domain out.</summary>
    public static CampaignParty? Find(DomainState state) => state.Find(Section);

    /// <summary>
    /// The campaign's party size: its <c>party</c> field, which a module set with
    /// this domain must give, one for a player who plays one character, or none (0 to 0) in a campaign without a party.
    /// </summary>
    public static (int Min, int Max) SizeOf(Definition campaign)
    {
        if (PlaysAlone(campaign))
        {
            return (1, 1);
        }

        if (!campaign.Json.TryGetProperty("party", out JsonElement party))
        {
            return (0, 0);
        }

        return (party.GetProperty("min").GetInt32(), party.GetProperty("max").GetInt32());
    }

    /// <summary>Whether the campaign names one character for the player (<c>player</c>), who has no party.</summary>
    public static bool PlaysAlone(Definition campaign) => campaign.Json.TryGetProperty("player", out _);

    /// <summary>Whether the campaign says who the player starts as: its <c>player</c> or its <c>starting_party</c>.</summary>
    public static bool NamesStarters(Definition campaign) => PlaysAlone(campaign) || campaign.Json.TryGetProperty("starting_party", out _);

    /// <summary>Whether <paramref name="domains"/> has this domain: without it the campaign has no party.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        ScriptCharacters.Register(domain);
        TemporaryCharacters.Register(domain);
        Placing.Register(domain);
        domain.TargetProvider(new Systemic.CharacterTargetProvider());
        domain.Kind(new DefinitionKind("event", Join, RunChange));
        domain.Kind(new DefinitionKind("event", Dismiss, RunChange));
        domain.Kind(new DefinitionKind("event", Experience, RunExperience));
        domain.Kind(new DefinitionKind("event", Milestone, RunMilestone));
        domain.Kind(new DefinitionKind("event", Improve, RunImprove));
        domain.Kind(new DefinitionKind("event", ChangeClass, RunChangeClass));
        domain.Command(new ReorderCommand());
        domain.Command(new ViewCommand());
        domain.Command(new LevelCommand());
        domain.Command(new ChangeClassCommand());
        domain.Command(new MilestoneCommand());
        domain.Command(new ImproveCommand());
        domain.Command(new FormerCommand());
        domain.Fact("joined", "A character joins a party: its ID, the character's and the number of members now.");
        domain.Fact("left", "A character leaves a party.");
        domain.Fact("party_placed", "A party that travels together was placed on a map or taken off it.");
        domain.Fact("party_order", "The party's new marching order.");
        domain.Fact("view", "What a member perceives of the current event's view.");
        domain.Fact("experience", "Experience shared out to the party.");
        domain.Fact("level", "A member gains a level, or has the experience for one that waits on choices.");
        domain.ClockWork(new ClockWork("characters.expire", ClockPhase.Effects, NextExpiry, context => Expire(CampaignContext.Of(context), context.NowMs)));
        domain.ScriptOperation(new ScriptOperation(SetCharacterTraitOp, ApplySetCharacterTrait));
        domain.ScriptOperation(new ScriptOperation(ManageRosterOp, ApplyManageRoster));
        domain.ScriptQuery(new ScriptQuery(
            "roster_members",
            "Returns every character across the active party (active: true) and reserve roster (active: false), with stable ID, name, race, class, level, portrait, and first-class traits.",
            [],
            ScriptField.RecordOf("members", RosterMemberInfo, "Active party and reserve roster characters.", list: true),
            (context, _) => QueryRosterMembers(CampaignContext.Of(context))));
    }

    private static readonly ScriptRecord RosterMemberInfo = new(
        "RosterMemberInfo",
        "One character in the campaign's active party or reserve roster.",
        [
            new("id", ExprType.Text, "Stable deterministic character ID."),
            new("name", ExprType.Text, "Character display name."),
            new("active", ExprType.Boolean, "True when the character is in the active party; false when waiting in the reserve roster."),
            new("race_id", ExprType.Text, "Qualified ID of the character's race, or null.", Nullable: true),
            new("class_id", ExprType.Text, "Qualified ID of the character's primary class, or null.", Nullable: true),
            new("class_text", ExprType.Text, "Human-readable class and level summary."),
            new("level", ExprType.Number, "Total character level."),
            new("portrait", ExprType.Text, "Qualified portrait asset ID, or null.", Nullable: true),
            ScriptField.ScalarMap("traits", "First-class persisted character traits."),
        ]);

    private static readonly DefinitionType SetCharacterTraitOp = new(
        "set_character_trait",
        "Sets or clears a first-class character trait (for example \"gender\" -> \"female\") on an active party or reserve roster member.",
        [
            new("member", new TextKind(), true, "The character's ID, in the active party or the roster."),
            new("trait", new TextKind(), true, "Trait ID (for example \"gender\" or \"alignment\")."),
            new("value", new OrNullKind(new TextKind()), false, "New string trait value, or null/empty to remove the trait."),
        ],
        """{ "op": "set_character_trait", "member": "aria.1", "trait": "gender", "value": "female" }""");

    private static readonly DefinitionType ManageRosterOp = new(
        "manage_roster",
        "Mutates the campaign's active party and reserve roster: create a character via CharacterRules (with traits, bonus points, skill pools, starting kits, and hooks), import a legacy character record via `character.import`, or rename, delete, activate, or deactivate a member while enforcing slot and active-party limits.",
        [
            new("action", new EnumKind(["create", "delete", "rename", "activate", "deactivate", "import_legacy"]), true, "Roster action to perform."),
            new("member", new TextKind(), false, "The character's ID, for delete, rename, activate, or deactivate. delete takes any character, such as one made with create_character."),
            new("name", new TextKind(), false, "New display name for rename (or fallback character name for create)."),
            new("active", new BooleanKind(), false, "For create or import_legacy: when true, adds directly to the active party (within max_active); default false adds to the reserve roster."),
            new("max_slots", new IntegerKind(), false, "Optional maximum total characters across active party + reserve roster (default 16)."),
            new("max_active", new IntegerKind(), false, "Optional maximum active party members (defaults to campaign.party.max or 6)."),
            new("request_json", new TextKind(), false, "For create: JSON object describing CreationRequest ({ name, class?, race?, attributes?, traits?, bonus_allocations?, pool_allocations?, spell_picks?, portrait?, creation?, features? })."),
            new("format", new TextKind(), false, "For import_legacy: legacy format identifier passed to `character.import`."),
            new("data_base64", new TextKind(), false, "For import_legacy: base64-encoded raw bytes of the legacy character record."),
            new("source", new TextKind(), false, "For import_legacy: optional source label passed to `character.import`."),
            new("seed", new TextKind(), false, "For import_legacy: optional deterministic unsigned 64-bit RNG seed as decimal text (for example \"639334378341234567\", using scope `tales.character`, matching CLI `--seed`); omit to roll from live campaign dice."),
        ],
        """{ "op": "manage_roster", "action": "rename", "member": "aria.1", "name": "Aria the Bold" }""");

    private static ScriptArg QueryRosterMembers(CampaignContext campaign)
    {
        List<IReadOnlyList<(string Name, ScriptArg Value)>> rows = [];
        void Append(Character c, bool active)
        {
            rows.Add(
            [
                ("id", ScriptArg.Of(c.Id)),
                ("name", ScriptArg.Of(c.Name)),
                ("active", ScriptArg.Of(active)),
                ("race_id", c.Race is Definition r ? ScriptArg.Of(r.QualifiedId) : ScriptArg.Null),
                ("class_id", c.Class is Definition cls ? ScriptArg.Of(cls.QualifiedId) : ScriptArg.Null),
                ("class_text", ScriptArg.Of(c.ClassText)),
                ("level", ScriptArg.Of(c.Level)),
                ("portrait", c.Portrait is Definition p ? ScriptArg.Of(p.QualifiedId) : ScriptArg.Null),
                ("traits", ScriptArg.Map(c.Traits.ToDictionary(e => e.Key, e => Value.Of(e.Value), StringComparer.Ordinal))),
            ]);
        }

        foreach (Character m in campaign.Campaign.Party)
        {
            Append(m, true);
        }

        foreach (Character r in campaign.Campaign.Roster)
        {
            Append(r, false);
        }

        return ScriptArg.Records(rows);
    }

    private static void ApplySetCharacterTrait(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string memberToken = json.GetProperty("member").GetString()!;
        string trait = json.GetProperty("trait").GetString()!.Trim();
        string? val = json.TryGetProperty("value", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.String
            ? vEl.GetString()
            : null;

        Character? target = FindRosterCharacter(campaign.Campaign, memberToken);
        if (target is null)
        {
            campaign.FactSink.Add(new RefusedFact($"set_character_trait: no character matches '{memberToken}'."));
            return;
        }

        if (string.IsNullOrWhiteSpace(val))
        {
            target.Traits.Remove(trait);
        }
        else
        {
            target.Traits[trait] = val!.Trim();
        }
    }

    private static void ApplyManageRoster(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignState state = campaign.Campaign;
        string action = json.GetProperty("action").GetString()!;
        int maxSlots = json.TryGetProperty("max_slots", out JsonElement msEl) && msEl.TryGetInt32(out int ms) && ms >= 1
            ? ms
            : CharacterRoster.DefaultMaxSlots;
        (int campMin, int campMax) = SizeOf(state.Campaign);
        int upperBound = campMax > 0 ? campMax : CharacterRoster.DefaultMaxActive;
        int requestedActive = json.TryGetProperty("max_active", out JsonElement maEl) && maEl.TryGetInt32(out int ma) && ma >= 1
            ? ma
            : upperBound;
        int maxActive = Math.Min(requestedActive, upperBound);
        bool addActive = json.TryGetProperty("active", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.True;
        string? memberToken = json.TryGetProperty("member", out JsonElement memEl) && memEl.ValueKind == JsonValueKind.String ? memEl.GetString() : null;
        string? nameToken = json.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() : null;

        bool CanReduceActiveParty(out string? minRefusal)
        {
            bool allowEmpty = state.Domains.Find(TavernDomain.Section)?.Open is not null || state.Stranded.Count > 0;
            if (!allowEmpty && state.Party.Count - 1 < campMin)
            {
                minRefusal = $"{state.Campaign.Name} requires at least {campMin} active party member(s) outside a tavern.";
                return false;
            }

            minRefusal = null;
            return true;
        }

        switch (action)
        {
            case "create":
            {
                if (state.Party.Count + state.Roster.Count >= maxSlots)
                {
                    campaign.FactSink.Add(new RefusedFact($"Roster is full ({state.Party.Count + state.Roster.Count}/{maxSlots} slots)."));
                    return;
                }

                if (addActive && state.Party.Count >= maxActive)
                {
                    campaign.FactSink.Add(new RefusedFact($"Active party is full ({state.Party.Count}/{maxActive} members)."));
                    return;
                }

                string? reqJson = json.TryGetProperty("request_json", out JsonElement rjEl) && rjEl.ValueKind == JsonValueKind.String ? rjEl.GetString() : null;
                CreationRequest? req = ParseCreationRequestJson(reqJson, nameToken, campaign.FactSink);
                if (req is null)
                {
                    return;
                }

                IReadOnlyList<ModuleStamp> stamps = Character.StampsOf(campaign.Rules);
                List<ModuleDiagnostic> problems = [];
                Character? created = CharacterRules.Create(campaign.Rules, stamps, req, context.Dice, problems);
                if (created is null || problems.Count > 0)
                {
                    campaign.FactSink.Add(new RefusedFact(string.Join("; ", problems.Select(p => p.Message))));
                    return;
                }

                if (addActive)
                {
                    state.Party.Add(created);
                    PackRules.Of(state.Campaign, state.Domains).Settle(state);
                    Domains.Tactics.PartyFormation.Settle(campaign.Rules, state);
                }
                else
                {
                    state.Characters.Wait(created, Waiting.Tavern);
                }

                break;
            }
            case "import_legacy":
            {
                if (state.Party.Count + state.Roster.Count >= maxSlots)
                {
                    campaign.FactSink.Add(new RefusedFact($"Roster is full ({state.Party.Count + state.Roster.Count}/{maxSlots} slots)."));
                    return;
                }

                if (addActive && state.Party.Count >= maxActive)
                {
                    campaign.FactSink.Add(new RefusedFact($"Active party is full ({state.Party.Count}/{maxActive} members)."));
                    return;
                }

                string format = json.TryGetProperty("format", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString()! : "auto";
                string b64 = json.TryGetProperty("data_base64", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString()! : "";
                string source = json.TryGetProperty("source", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString()! : "legacy-import";
                byte[] rawBytes;
                try
                {
                    rawBytes = Convert.FromBase64String(b64);
                }
                catch (FormatException ex)
                {
                    campaign.FactSink.Add(new RefusedFact($"manage_roster import_legacy: invalid base64 payload: {ex.Message}"));
                    return;
                }

                IReadOnlyList<ModuleStamp> stamps = Character.StampsOf(campaign.Rules);
                ModuleStamp targetRuleset = Character.RulesetStampOf(campaign.Rules)
                    ?? stamps.FirstOrDefault()
                    ?? new ModuleStamp(state.Campaign.Module, new ModuleVersion(1, 0, 0));
                ITalesRandomStream? explicitStream = null;
                DiceRoller? importDice = context.Dice;
                if (json.TryGetProperty("seed", out JsonElement seedEl) && seedEl.ValueKind != JsonValueKind.Null)
                {
                    ulong explicitSeed;
                    if (seedEl.ValueKind == JsonValueKind.String)
                    {
                        string seedText = seedEl.GetString()?.Trim() ?? "";
                        if (!ulong.TryParse(seedText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out explicitSeed))
                        {
                            campaign.FactSink.Add(new RefusedFact($"manage_roster import_legacy: seed '{seedText}' must be an unsigned 64-bit integer."));
                            return;
                        }
                    }
                    else if (seedEl.ValueKind == JsonValueKind.Number)
                    {
                        if (!seedEl.TryGetUInt64(out explicitSeed))
                        {
                            campaign.FactSink.Add(new RefusedFact("manage_roster import_legacy: seed must be an unsigned 64-bit integer."));
                            return;
                        }
                    }
                    else
                    {
                        campaign.FactSink.Add(new RefusedFact("manage_roster import_legacy: seed must be unsigned 64-bit decimal text."));
                        return;
                    }

                    explicitStream = DeterministicRandom.Shared.CreateScoped(explicitSeed, CharacterImport.DefaultRandomScope);
                    importDice = new DiceRoller(DeterministicRandom.Shared, explicitStream);
                }

                LegacyCharacterImportResult imported;
                using (explicitStream)
                {
                    imported = CharacterImport.ImportLegacy(
                        rawBytes,
                        format,
                        source,
                        campaign.Rules,
                        stamps,
                        targetRuleset,
                        state.Campaign,
                        CharacterImportPolicy.FromCampaign(state.Campaign),
                        importDice);
                }
                if (!imported.Succeeded || imported.Character is null)
                {
                    campaign.FactSink.Add(new RefusedFact(string.Join("; ", imported.Problems.Select(p => p.Message))));
                    return;
                }

                // Validate all story_flags against declared campaign variables BEFORE mutating state (R12007-3).
                List<(string VariableId, Value Value)> resolvedFlags = [];
                foreach ((string flagKey, Value flagVal) in imported.StoryFlags)
                {
                    if (!CampaignRunner.TryResolveStoryFlag(campaign.Rules, flagKey, flagVal, out string? varId, out string? flagError))
                    {
                        campaign.FactSink.Add(new RefusedFact($"manage_roster import_legacy: {flagError}"));
                        return;
                    }

                    resolvedFlags.Add((varId!, flagVal));
                }

                foreach ((string varId, Value flagVal) in resolvedFlags)
                {
                    state.Variables[varId] = flagVal;
                }

                if (addActive)
                {
                    state.Party.Add(imported.Character);
                    PackRules.Of(state.Campaign, state.Domains).Settle(state);
                    Domains.Tactics.PartyFormation.Settle(campaign.Rules, state);
                }
                else
                {
                    state.Characters.Wait(imported.Character, Waiting.Tavern);
                }

                break;
            }
            case "delete":
            {
                Character? target = FindRosterCharacter(state, memberToken) ?? (memberToken is null ? null : state.Characters.AllCharacters.Find(memberToken));
                if (target is null)
                {
                    campaign.FactSink.Add(new RefusedFact($"manage_roster delete: {NoSuchCharacter(state, memberToken)}"));
                    return;
                }

                if (state.Party.Contains(target))
                {
                    if (!CanReduceActiveParty(out string? minRefusal))
                    {
                        campaign.FactSink.Add(new RefusedFact($"manage_roster delete: {minRefusal}"));
                        return;
                    }

                    campaign.Runner.ItemMoves.Leaving(target);
                    state.Party.Remove(target);
                    Systemic.SystemicDomain.MarkClockIndexDirty(state);
                    Domains.Tactics.PartyFormation.Settle(campaign.Rules, state);
                }

                campaign.Runner.Temporaries.Raise(campaign, target, TemporaryCharacters.Deleted);
                (int behaviors, int timers) = campaign.Runner.Temporaries.Remove(target);
                if (behaviors > 0)
                {
                    string owner = Sdk.Scripts.BehaviorOwner.KeyOf(Kernel.Modules.ScriptBehavior.CharacterOwner, target.Id);
                    campaign.FactSink.Add(new Sdk.Scripts.BehaviorOwnerFact("clear", owner, null, behaviors, timers));
                }

                break;
            }
            case "rename":
            {
                Character? target = FindRosterCharacter(state, memberToken);
                if (target is null)
                {
                    campaign.FactSink.Add(new RefusedFact($"manage_roster rename: {NoSuchCharacter(state, memberToken)}"));
                    return;
                }

                if (string.IsNullOrWhiteSpace(nameToken))
                {
                    campaign.FactSink.Add(new RefusedFact("manage_roster rename requires a non-empty 'name'."));
                    return;
                }

                target.Name = nameToken!.Trim();
                break;
            }
            case "activate":
            {
                Character? target = FindRosterCharacter(state, memberToken);
                if (target is null)
                {
                    campaign.FactSink.Add(new RefusedFact($"manage_roster activate: {NoSuchCharacter(state, memberToken)}"));
                    return;
                }

                if (state.Party.Contains(target))
                {
                    return;
                }

                if (state.Party.Count >= maxActive)
                {
                    campaign.FactSink.Add(new RefusedFact($"Active party is full ({state.Party.Count}/{maxActive} members)."));
                    return;
                }

                state.Party.Add(target);
                Systemic.SystemicDomain.MarkClockIndexDirty(state);
                PackRules.Of(state.Campaign, state.Domains).Settle(state);
                Domains.Tactics.PartyFormation.Settle(campaign.Rules, state);
                break;
            }
            case "deactivate":
            {
                Character? target = FindRosterCharacter(state, memberToken);
                if (target is null)
                {
                    campaign.FactSink.Add(new RefusedFact($"manage_roster deactivate: {NoSuchCharacter(state, memberToken)}"));
                    return;
                }

                if (state.Roster.Contains(target))
                {
                    return;
                }

                if (!CanReduceActiveParty(out string? minRefusal))
                {
                    campaign.FactSink.Add(new RefusedFact($"manage_roster deactivate: {minRefusal}"));
                    return;
                }

                state.Party.Remove(target);
                Systemic.SystemicDomain.MarkClockIndexDirty(state);
                state.Characters.Wait(target, Waiting.Tavern);
                Domains.Tactics.PartyFormation.Settle(campaign.Rules, state);
                break;
            }
        }
    }

    /// <summary>The active or waiting character with this exact ID.</summary>
    private static Character? FindRosterCharacter(CampaignState state, string? id) =>
        ScriptMembers.Find(state.Party, id) ?? ScriptMembers.Find(state.Roster, id);

    private static string NoSuchCharacter(CampaignState state, string? id) =>
        ScriptMembers.Unknown([.. state.Party, .. state.Roster], id ?? "", "party or roster character");

    private static CreationRequest? ParseCreationRequestJson(string? requestJson, string? fallbackName, List<PlayFact> facts)
    {
        if (string.IsNullOrWhiteSpace(requestJson))
        {
            return new CreationRequest(fallbackName ?? "Unnamed", null, null);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestJson!);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                facts.Add(new RefusedFact("manage_roster create: request_json must be a JSON object."));
                return null;
            }

            string name = root.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nEl.GetString())
                ? nEl.GetString()!.Trim()
                : (fallbackName ?? "Unnamed");
            string? cls = root.TryGetProperty("class", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
            string? race = root.TryGetProperty("race", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
            string? creation = root.TryGetProperty("creation", out JsonElement crEl) && crEl.ValueKind == JsonValueKind.String ? crEl.GetString() : null;
            string? portrait = root.TryGetProperty("portrait", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;

            Dictionary<string, decimal>? attrs = CharacterRules.ReadDecMap(root, "attributes");
            Dictionary<string, string>? traits = CharacterRules.ReadStringMap(root, "traits");
            Dictionary<string, decimal>? bonus = CharacterRules.ReadDecMap(root, "bonus_allocations");
            List<string>? features = ReadStringList(root, "features");
            List<string>? spellPicks = ReadStringList(root, "spell_picks");
            List<string>? equipmentPicks = ReadStringList(root, "equipment_picks") ?? ReadStringList(root, "equipment");

            Dictionary<string, IReadOnlyDictionary<string, decimal>>? poolAllocs = null;
            if (root.TryGetProperty("pool_allocations", out JsonElement paEl) && paEl.ValueKind == JsonValueKind.Object)
            {
                poolAllocs = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal);
                foreach (JsonProperty poolProp in paEl.EnumerateObject())
                {
                    if (CharacterRules.ReadDecMap(paEl, poolProp.Name) is Dictionary<string, decimal> spends)
                    {
                        poolAllocs[poolProp.Name] = spends;
                    }
                }
            }

            return new CreationRequest(
                name,
                cls,
                race,
                Attributes: attrs,
                Creation: creation,
                Features: features,
                Traits: traits,
                BonusAllocations: bonus,
                PoolAllocations: poolAllocs,
                SpellPicks: spellPicks,
                Portrait: portrait,
                EquipmentPicks: equipmentPicks);
        }
        catch (JsonException ex)
        {
            facts.Add(new RefusedFact($"manage_roster create: request_json is invalid JSON: {ex.Message}"));
            return null;
        }
    }

    private static List<string>? ReadStringList(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string> result = [];
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                result.Add(item.GetString()!.Trim());
            }
        }

        return result;
    }

    /// <summary>When the next party member's non-systemic timed condition runs out.</summary>
    private static ClockDeadline? NextExpiry(DomainContext context)
    {
        return NextTimers(CampaignContext.Of(context)).SimulationMs is long due ? new ClockDeadline(ClockTimeBasis.Simulation, due) : null;
    }

    /// <summary>
    /// When the next of everyone's own timers runs out: those on the simulation clock, and those in calendar days.
    /// Everyone is looked at only after some condition or timer changed, so people who wait cost a clock step nothing.
    /// </summary>
    internal static (long? SimulationMs, long? CalendarMs) NextTimers(CampaignContext context)
    {
        CharacterCollection characters = context.Campaign.Characters.AllCharacters;
        if (characters.NextTimers is { } known && known.Of == characters.TimerChanges)
        {
            return (known.SimulationMs, known.CalendarMs);
        }

        Func<Conditions.ActiveCondition, bool>? filter = OwnTimers(context);
        CalendarConfig calendar = context.Runner.Calendar;
        long? simulation = null;
        long? days = null;
        foreach (Character character in characters.All)
        {
            if (character.ActiveConditions.Count == 0)
            {
                continue;
            }

            context.Runner.Claims.HoldTimers(character.ActiveConditions, Claims.Holds(context.Campaign, character));
            simulation = Earlier(simulation, character.ActiveConditions.NextExpiryMs(filter));
            foreach (Conditions.ActiveCondition condition in character.ActiveConditions.Entries)
            {
                if (condition.Expiry.Kind == Conditions.ConditionExpiryKind.Days && condition.ExpiryHeldAt is null)
                {
                    days = Earlier(days, calendar.DaysToGameMs(condition.Expiry.DecimalValue));
                }
            }
        }

        characters.NextTimers = (characters.TimerChanges, simulation, days);
        return (simulation, days);

        static long? Earlier(long? one, long? other) => one is null ? other : other is null ? one : Math.Min(one.Value, other.Value);
    }

    /// <summary>
    /// Ends every character's non-systemic conditions whose clock-millisecond timer is at or before <paramref name="nowMs"/>,
    /// wherever they are: the party in its order, then the others by ID.
    /// </summary>
    private static void Expire(CampaignContext context, long nowMs)
    {
        CampaignState campaign = context.Campaign;
        Func<Conditions.ActiveCondition, bool>? filter = OwnTimers(context);
        List<Character> expired = [];
        foreach (Character character in campaign.Party.Concat(campaign.Characters.AllCharacters.All.Where(character => !campaign.Party.Contains(character))).ToList())
        {
            List<Definition> ended = character.Durable.ExpireAt(nowMs, filter);
            foreach (Definition condition in ended)
            {
                Systemic.StimulusEngine.ConditionEnded(context.Runner, character, condition, nowMs, context.FactSink);
            }

            if (ended.Count > 0)
            {
                expired.Add(character);
            }
        }

        if (expired.Count > 0)
        {
            context.Runner.NoteFalls(expired, context.Dice, context.FactSink);
        }
    }

    /// <summary>The timers this domain runs: all of them, or in a ruleset with systemic conditions those <see cref="Systemic.StimulusEngine.AdvanceClock"/> doesn't.</summary>
    private static Func<Conditions.ActiveCondition, bool>? OwnTimers(DomainContext context) =>
        Systemic.SystemicDomain.Find(context.State) is not null ? static entry => !Systemic.StimulusEngine.IsSystemicTimed(entry) : null;

    private static IDefinition? RunChange(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.PartyMembers.Change((Definition)evt, campaign.FactSink);
    }

    private static IDefinition? RunExperience(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Advancement.Experience((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static IDefinition? RunMilestone(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Advancement.Milestone((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static IDefinition? RunImprove(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Advancement.Improve((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static IDefinition? RunChangeClass(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Advancement.ChangeClassEvent((Definition)evt, context.Dice, campaign.FactSink);
    }

    /// <summary>A member command: the verb, a member token, then the words <see cref="Accepts"/> takes after it.</summary>
    private abstract class MemberCommand : Command<(int Member, string[] Words)>
    {
        protected virtual bool Accepts(IReadOnlyList<string> rest) => true;

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string[] Words) payload)
        {
            payload = default;
            if (words.Count < 2
                || !CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int member)
                || !Accepts([.. words.Skip(2)]))
            {
                return false;
            }

            payload = (member, [.. words.Skip(2)]);
            return true;
        }
    }

    private sealed class ReorderCommand : Command<string[]>
    {
        public override string Verb => "reorder";

        public override IReadOnlyList<string> Syntax => ["reorder <from> <to>", "reorder <1> <2> ..."];

        public override string Description => "Swaps two members (1-based), or sets the whole marching order.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string[] payload)
        {
            payload = [.. words.Skip(1)];
            return words.Count >= 3;
        }

        public override void Run(DomainContext context, string[] payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.PartyMembers.Reorder(payload, campaign.FactSink);
        }
    }

    private sealed class ViewCommand : MemberCommand
    {
        public override string Verb => "view";

        public override IReadOnlyList<string> Syntax => ["view <member>"];

        public override string Description => "The member's sheet, or, while an event has views, what the member perceives of it.";

        protected override bool Accepts(IReadOnlyList<string> rest) => rest.Count == 0;

        public override void Run(DomainContext context, (int Member, string[] Words) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.PartyMembers.View(payload.Member, campaign.FactSink);
        }
    }

    private sealed class LevelCommand : Command<(int? Member, string[] Words)>
    {
        public override string Verb => "level";

        public override IReadOnlyList<string> Syntax => ["level <member>", "level all", "level <member> --class <id> --feature <id>,... --boosts <id>,... --choice <step>=<id>"];

        public override string Description => "The member (or every ready member with `level all`) takes all levels it has the experience for, with any choices they need.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int? Member, string[] Words) payload)
        {
            payload = default;
            if (words.Count == 2 && string.Equals(words[1], "all", StringComparison.OrdinalIgnoreCase))
            {
                payload = (null, []);
                return true;
            }

            if (words.Count >= 2 && CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int member))
            {
                payload = (member, [.. words.Skip(2)]);
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (int? Member, string[] Words) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (payload.Member is int member)
            {
                campaign.Runner.Advancement.Level(member, payload.Words, context.Dice, campaign.FactSink);
            }
            else
            {
                campaign.Runner.Advancement.AdvanceAll(context.Dice, campaign.FactSink);
            }
        }
    }

    private sealed class ChangeClassCommand : Command<(int Member, string Class, IReadOnlyList<string>? Features)>
    {
        public override string Verb => "change_class";

        public override IReadOnlyList<string> Syntax => ["change_class <member> <class> [--feature <id>]"];

        public override string Description => "Changes a member's class outside a training event when advancement.reclass.free is true.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string Class, IReadOnlyList<string>? Features) payload)
        {
            payload = default;
            if (words.Count < 3 || !CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int member))
            {
                return false;
            }

            List<string>? features = null;
            for (int index = 3; index < words.Count; index++)
            {
                if (words[index].Equals("--feature", StringComparison.OrdinalIgnoreCase))
                {
                    if (index + 1 >= words.Count)
                    {
                        return false;
                    }

                    features ??= [];
                    features.AddRange(words[++index].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                }
                else
                {
                    return false;
                }
            }

            payload = (member, words[2], features);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string Class, IReadOnlyList<string>? Features) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            bool freeAllowed = campaign.Rules.Advancement is Definition adv
                && adv.Json.TryGetProperty("reclass", out JsonElement rc)
                && rc.TryGetProperty("free", out JsonElement freeEl)
                && freeEl.ValueKind == JsonValueKind.True;
            if (!freeAllowed)
            {
                campaign.FactSink.Add(new RustyTales.Kernel.Facts.RefusedFact("This ruleset does not allow free out-of-training class changes (set advancement.reclass.free: true, or use a training event)."));
                return;
            }

            campaign.Runner.Advancement.ChangeClass(payload.Member, payload.Class, new ChangeClassOptions(RequireConfig: true, Features: payload.Features), context.Dice, campaign.FactSink);
        }
    }

    private sealed class MilestoneCommand : MemberCommand
    {
        public override string Verb => "milestone";

        public override IReadOnlyList<string> Syntax => ["milestone <member> --raise <id>,... --swap <from=to>,... --feature <id>,..."];

        public override string Description => "Applies the ruleset's milestone choices to the member.";

        public override void Run(DomainContext context, (int Member, string[] Words) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Advancement.MilestoneCommand(payload.Member, payload.Words, context.Dice, campaign.FactSink);
        }
    }

    private sealed class ImproveCommand : MemberCommand
    {
        public override string Verb => "improve";

        public override IReadOnlyList<string> Syntax => ["improve <member>"];

        public override string Description => "Runs the ruleset's improvement checks on the member's marked skills.";

        public override void Run(DomainContext context, (int Member, string[] Words) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Advancement.ImproveCommand(payload.Member, context.Dice, campaign.FactSink);
        }
    }

    private sealed class FormerCommand : MemberCommand
    {
        public override string Verb => "former";

        public override IReadOnlyList<string> Syntax => ["former <member> on", "former <member> off"];

        public override string Description => "A dual-classed member calls on its former classes, forfeiting the adventure's experience, or stops.";

        protected override bool Accepts(IReadOnlyList<string> rest) => rest.Count == 1 && rest[0] is "on" or "off";

        public override void Run(DomainContext context, (int Member, string[] Words) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Advancement.Former(payload.Member, payload.Words[0] == "on", campaign.FactSink);
        }
    }
}
