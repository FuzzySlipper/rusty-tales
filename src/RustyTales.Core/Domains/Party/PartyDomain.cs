using System.Globalization;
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

/// <summary>
/// The campaign's characters: the party in its marching order, the NPCs who
/// left it, the reserve roster waiting at a tavern, the characters stranded
/// where a wiped party fell, and the member a scene or payment last chose.
/// </summary>
public sealed class CampaignParty
{
    /// <summary>Identity allocation for the lifetime of this campaign.</summary>
    public CharacterIds Ids { get; } = new();

    public List<Character> Members { get; } = [];

    /// <summary>NPCs currently outside the party; the same character moves between these and <see cref="Members"/>.</summary>
    public List<Character> AbsentNpcs { get; } = [];

    /// <summary>Reserve adventurers waiting at the campaign's town tavern, available to add or swap into the active party.</summary>
    public List<Character> Roster { get; } = [];

    /// <summary>Characters left stranded/fallen at dungeon coordinates after a non-fatal party wipe.</summary>
    public List<StrandedCharacter> Stranded { get; } = [];

    /// <summary>The 1-based member a scene or payment last chose, if any.</summary>
    public int? Selected { get; set; }
}

/// <summary>
/// The party and its characters. A module set that leaves it out plays with
/// no party: a single avatar or a world of its own keeps its own state.
/// </summary>
public sealed class PartyDomain : ITalesDomain
{
    /// <summary>The campaign's characters, saved.</summary>
    public static PartySection Section { get; } = new();

    /// <summary>The join event kind: an NPC joins the party.</summary>
    public static DefinitionType Join { get; } = new(
        "join",
        "Adds a predefined NPC to the party, within the campaign maximum. An absent NPC rejoins with its existing state; one already present is refused.",
        [new("npc", new ReferenceKind("npc"), true, "The NPC."), EventTypes.Next, new("on_refused", new ReferenceKind("event"), false, "Fallback when the party is full or the NPC already present; without it the chain ends.")],
        """{ "type": "event", "id": "recruit", "kind": "join", "npc": "guide", "next": "gate", "on_refused": "gate" }""");

    /// <summary>The dismiss event kind: an NPC leaves the party.</summary>
    public static DefinitionType Dismiss { get; } = new(
        "dismiss",
        "Moves an NPC out of the party, preserving it for later rejoining and saves. The party cannot fall below its campaign minimum.",
        [new("npc", new ReferenceKind("npc"), true, "The NPC to remove; player characters are unaffected."), EventTypes.Next, new("on_refused", new ReferenceKind("event"), false, "Fallback when absent or at the minimum; without it the chain ends.")],
        """{ "type": "event", "id": "dismiss_guide", "kind": "dismiss", "npc": "guide", "next": "gate" }""");

    /// <summary>The experience event kind: the party is awarded experience.</summary>
    public static DefinitionType Experience { get; } = new(
        "experience",
        "Awards experience to the party, as for a quest done or a puzzle solved. Characters gain the levels it reaches that need no choice; the others wait for a level command.",
        [
            new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), true, "Experience awarded, for example \"500\"; split as fights' awards are (see the advancement's experience_to) unless each is true."),
            new("each", new BooleanKind(), false, "If true, every character gets the whole amount. Without it, the amount is shared."),
            new("text", new TextKind(), false, "What the party sees first."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "quest_done", "kind": "experience", "amount": "500", "text": "The abbot thanks you.", "next": "abbey" }""");

    /// <summary>The milestone event kind: a ruleset milestone for one member or all.</summary>
    public static DefinitionType Milestone { get; } = new(
        "milestone",
        "Applies a ruleset milestone to one party member or every member. Choices are data, so Fate swaps, raises and new stunts use the same campaign hook.",
        [
            new("text", new TextKind(), true, "What the party sees first."),
            new("member", new IntegerKind(), false, "Party member number; omit to apply the milestone to every member."),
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
        "Runs the ruleset's marked-skill improvement checks for one party member or every member.",
        [
            new("text", new TextKind(), true, "What the party sees first."),
            new("member", new IntegerKind(), false, "Party member number; omit to improve every member."),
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
    /// this domain must give, or none (0 to 0) in a campaign without a party.
    /// </summary>
    public static (int Min, int Max) SizeOf(Definition campaign)
    {
        if (!campaign.Json.TryGetProperty("party", out JsonElement party))
        {
            return (0, 0);
        }

        return (party.GetProperty("min").GetInt32(), party.GetProperty("max").GetInt32());
    }

    /// <summary>Whether <paramref name="domains"/> has this domain: without it the campaign has no party.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.TargetProvider(new Systemic.PartyTargetProvider());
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
        domain.Fact("joined", "An NPC joins the party.");
        domain.Fact("dismissed", "An NPC leaves the party, kept for rejoining.");
        domain.Fact("party_order", "The party's new marching order.");
        domain.Fact("view", "What a member perceives of the current event's view.");
        domain.Fact("experience", "Experience shared out to the party.");
        domain.Fact("level", "A member gains a level, or has the experience for one that waits on choices.");
        domain.ClockWork(new ClockWork("party.expire", ClockPhase.Effects, NextExpiry, context => Expire(CampaignContext.Of(context), context.NowMs)));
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
            new("member", new TextKind(), true, "Target character (1-based party index, stable ID, or name across active party and roster)."),
            new("trait", new TextKind(), true, "Trait ID (for example \"gender\" or \"alignment\")."),
            new("value", new OrNullKind(new TextKind()), false, "New string trait value, or null/empty to remove the trait."),
        ],
        """{ "op": "set_character_trait", "member": "1", "trait": "gender", "value": "female" }""");

    private static readonly DefinitionType ManageRosterOp = new(
        "manage_roster",
        "Mutates the campaign's active party and reserve roster: create a character via CharacterRules (with traits, bonus points, skill pools, starting kits, and hooks), import a legacy character record via `character.import`, or rename, delete, activate, or deactivate a member while enforcing slot and active-party limits.",
        [
            new("action", new EnumKind(["create", "delete", "rename", "activate", "deactivate", "import_legacy"]), true, "Roster action to perform."),
            new("member", new TextKind(), false, "Target character selector (stable ID, name, or 1-based slot) for delete, rename, activate, or deactivate."),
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
        """{ "op": "manage_roster", "action": "rename", "member": "aria", "name": "Aria the Bold" }""");

    private static ScriptArg QueryRosterMembers(CampaignContext campaign)
    {
        List<IReadOnlyList<(string Name, ScriptArg Value)>> rows = [];
        void Append(Character c, bool active)
        {
            rows.Add(
            [
                ("id", ScriptArg.Of(c.EffectiveId)),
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

                state.Characters.Ids.Player(created);
                if (addActive)
                {
                    state.Party.Add(created);
                    PackRules.Of(state.Campaign, state.Domains).Settle(state);
                    Domains.Tactics.PartyFormation.Settle(campaign.Rules, state);
                }
                else
                {
                    state.Roster.Add(created);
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

                state.Characters.Ids.Player(imported.Character);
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
                    state.Roster.Add(imported.Character);
                }

                break;
            }
            case "delete":
            {
                Character? target = !string.IsNullOrWhiteSpace(memberToken) ? FindRosterCharacter(state, memberToken!) : null;
                if (target is null)
                {
                    campaign.FactSink.Add(new RefusedFact($"manage_roster delete: no character matches '{memberToken}'."));
                    return;
                }

                if (!state.Roster.Remove(target))
                {
                    if (!CanReduceActiveParty(out string? minRefusal))
                    {
                        campaign.FactSink.Add(new RefusedFact($"manage_roster delete: {minRefusal}"));
                        return;
                    }

                    state.Party.Remove(target);
                    Systemic.SystemicDomain.MarkClockIndexDirty(state);
                    Domains.Tactics.PartyFormation.Settle(campaign.Rules, state);
                }

                break;
            }
            case "rename":
            {
                Character? target = !string.IsNullOrWhiteSpace(memberToken) ? FindRosterCharacter(state, memberToken!) : null;
                if (target is null)
                {
                    campaign.FactSink.Add(new RefusedFact($"manage_roster rename: no character matches '{memberToken}'."));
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
                Character? target = !string.IsNullOrWhiteSpace(memberToken) ? FindRosterCharacter(state, memberToken!) : null;
                if (target is null)
                {
                    campaign.FactSink.Add(new RefusedFact($"manage_roster activate: no character matches '{memberToken}'."));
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

                state.Roster.Remove(target);
                state.Party.Add(target);
                Systemic.SystemicDomain.MarkClockIndexDirty(state);
                PackRules.Of(state.Campaign, state.Domains).Settle(state);
                Domains.Tactics.PartyFormation.Settle(campaign.Rules, state);
                break;
            }
            case "deactivate":
            {
                Character? target = !string.IsNullOrWhiteSpace(memberToken) ? FindRosterCharacter(state, memberToken!) : null;
                if (target is null)
                {
                    campaign.FactSink.Add(new RefusedFact($"manage_roster deactivate: no character matches '{memberToken}'."));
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
                state.Roster.Add(target);
                Domains.Tactics.PartyFormation.Settle(campaign.Rules, state);
                break;
            }
        }
    }

    private static Character? FindRosterCharacter(CampaignState state, string selector)
    {
        string trimmed = selector.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
            && idx >= 1 && idx <= state.Party.Count)
        {
            return state.Party[idx - 1];
        }

        foreach (Character c in state.Party)
        {
            if (string.Equals(c.EffectiveId, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return c;
            }
        }

        foreach (Character c in state.Roster)
        {
            if (string.Equals(c.EffectiveId, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return c;
            }
        }

        return null;
    }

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
        CampaignContext campaign = CampaignContext.Of(context);
        Func<Conditions.ActiveCondition, bool>? filter = Systemic.SystemicDomain.Find(context.State) is not null
            ? static entry => !Systemic.StimulusEngine.IsSystemicTimed(entry)
            : null;
        long? earliest = null;
        foreach (Character character in campaign.Campaign.Party)
        {
            if (character.ActiveConditions.NextExpiryMs(filter) is long at)
            {
                earliest = earliest is null ? at : Math.Min(earliest.Value, at);
            }
        }

        return earliest is long due ? new ClockDeadline(ClockTimeBasis.Simulation, due) : null;
    }

    /// <summary>Ends every party member's non-systemic conditions whose clock-millisecond timer is at or before <paramref name="nowMs"/> (systemic timed conditions are owned exclusively by <see cref="Systemic.StimulusEngine.AdvanceClock"/>).</summary>
    private static void Expire(CampaignContext context, long nowMs)
    {
        CampaignState campaign = context.Campaign;
        Func<Conditions.ActiveCondition, bool>? filter = Systemic.SystemicDomain.Find(context.State) is not null
            ? static entry => !Systemic.StimulusEngine.IsSystemicTimed(entry)
            : null;
        for (int index = 0; index < campaign.Party.Count; index++)
        {
            Character character = campaign.Party[index];
            foreach (Definition condition in character.Durable.ExpireAt(nowMs, filter))
            {
                context.Emit(new SceneConditionFact(index + 1, character.Name, condition.Name, false));
            }
        }
    }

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

        public override IReadOnlyList<string> Syntax => ["level <member>", "level all", "level <member> --class <id> --feature <id>,... --boosts <id>,..."];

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

/// <summary>
/// <c>{ "members": [character, ...], "absent_npcs": [...], "roster"?: [...],
/// "stranded"?: [{ "area", "x", "y", "character" }, ...], "selected"? }</c>.
/// Characters are written as character files are. A definition a character
/// names that the modules no longer have is left out of it with a warning;
/// so is a stranded character whose area is gone.
/// </summary>
public sealed class PartySection : StateSection<CampaignParty>
{
    private static readonly string[] Fields = ["members", "absent_npcs", "roster", "stranded", "selected", "next_character_number", "used_character_ids"];

    public override string Id => "party";

    public override int Version => 2;

    public override CampaignParty Create() => new();

    public override void Write(Utf8JsonWriter writer, CampaignParty state)
    {
        writer.WriteNumber("next_character_number", state.Ids.NextNumber);
        writer.WriteStartArray("used_character_ids");
        foreach (string id in state.Ids.Named.Order(StringComparer.Ordinal))
        {
            writer.WriteStringValue(id);
        }

        writer.WriteEndArray();
        writer.WriteStartArray("members");
        foreach (Character character in state.Members)
        {
            CharacterFile.Write(writer, character);
        }

        writer.WriteEndArray();
        writer.WriteStartArray("absent_npcs");
        foreach (Character character in state.AbsentNpcs.OrderBy(character => character.Npc!.QualifiedId, StringComparer.Ordinal))
        {
            CharacterFile.Write(writer, character);
        }

        writer.WriteEndArray();
        if (state.Roster.Count > 0)
        {
            writer.WriteStartArray("roster");
            foreach (Character character in state.Roster)
            {
                CharacterFile.Write(writer, character);
            }

            writer.WriteEndArray();
        }

        if (state.Stranded.Count > 0)
        {
            writer.WriteStartArray("stranded");
            foreach (StrandedCharacter entry in state.Stranded)
            {
                writer.WriteStartObject();
                writer.WriteString("area", entry.Area.QualifiedId);
                writer.WriteNumber("x", entry.X);
                writer.WriteNumber("y", entry.Y);
                writer.WritePropertyName("character");
                CharacterFile.Write(writer, entry.Character);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (state.Selected is int selected)
        {
            writer.WriteNumber("selected", selected);
        }
    }

    public override CampaignParty Read(JsonElement json, StateReadContext context)
    {
        CampaignParty party = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The party state must be an object { \"members\", \"absent_npcs\", \"roster\"?, \"stranded\"?, \"selected\"? }.");
            return party;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not a party field. Fields: {string.Join(", ", Fields)}.");
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        Character? Character(JsonElement character, string at) => CharacterFile.Read(character, at, rules, context.Error, context.Dropped);

        if (!json.TryGetProperty("next_character_number", out JsonElement counter)
            || counter.ValueKind != JsonValueKind.Number || !counter.TryGetInt64(out long nextNumber) || nextNumber < 1)
        {
            context.Error("$.next_character_number", "Expected the next positive campaign character number.");
        }
        else
        {
            party.Ids.NextNumber = nextNumber;
        }

        if (!json.TryGetProperty("used_character_ids", out JsonElement usedIds) || usedIds.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.used_character_ids", "Expected the list of written and keyed character IDs already used by this campaign.");
        }
        else
        {
            int index = 0;
            foreach (JsonElement id in usedIds.EnumerateArray())
            {
                if (id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()) || !party.Ids.Named.Add(id.GetString()!))
                {
                    context.Error($"$.used_character_ids[{index}]", "Expected a distinct nonempty character ID.");
                }

                index++;
            }
        }

        if (!json.TryGetProperty("members", out JsonElement members) || members.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.members", "Missing \"members\": the party's characters, in marching order.");
        }
        else
        {
            int index = 0;
            foreach (JsonElement character in members.EnumerateArray())
            {
                if (Character(character, $"$.members[{index}]") is Character read)
                {
                    party.Members.Add(read);
                }

                index++;
            }
        }

        if (!json.TryGetProperty("absent_npcs", out JsonElement absent) || absent.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.absent_npcs", "absent_npcs must be an array of NPC characters outside the party.");
        }
        else
        {
            int index = 0;
            foreach (JsonElement data in absent.EnumerateArray())
            {
                if (Character(data, $"$.absent_npcs[{index}]") is Character character)
                {
                    if (character.Npc is null)
                    {
                        context.Error($"$.absent_npcs[{index}].npc", "An absent character must name its npc definition.");
                    }
                    else
                    {
                        party.AbsentNpcs.Add(character);
                    }
                }

                index++;
            }
        }

        if (json.TryGetProperty("roster", out JsonElement roster))
        {
            if (roster.ValueKind != JsonValueKind.Array)
            {
                context.Error("$.roster", "roster must be an array of waiting characters.");
            }
            else
            {
                int index = 0;
                foreach (JsonElement data in roster.EnumerateArray())
                {
                    if (Character(data, $"$.roster[{index}]") is Character character)
                    {
                        party.Roster.Add(character);
                    }

                    index++;
                }
            }
        }

        if (json.TryGetProperty("stranded", out JsonElement stranded))
        {
            ReadStranded(stranded, party, rules, context, Character);
        }

        if (json.TryGetProperty("selected", out JsonElement selected))
        {
            if (selected.ValueKind != JsonValueKind.Number || !selected.TryGetInt32(out int member) || member < 1)
            {
                context.Error("$.selected", "selected must be a positive 1-based party member index.");
            }
            else
            {
                party.Selected = member;
            }
        }

        foreach (var duplicate in party.Members
            .Concat(party.AbsentNpcs)
            .Concat(party.Roster)
            .Concat(party.Stranded.Select(entry => entry.Character))
            .Where(character => character.Npc is not null)
            .GroupBy(character => character.Npc)
            .Where(group => group.Count() > 1))
        {
            context.Error("$.absent_npcs", $"NPC {duplicate.Key!.QualifiedId} appears more than once; keep one copy across members, roster, absent_npcs and stranded.");
        }

        HashSet<string> characterIds = new(StringComparer.Ordinal);
        foreach (Character character in party.Members.Concat(party.AbsentNpcs).Concat(party.Roster).Concat(party.Stranded.Select(entry => entry.Character)))
        {
            if (string.IsNullOrWhiteSpace(character.Id) || !characterIds.Add(character.Id))
            {
                context.Error("$", $"Each saved character must have a distinct ID; '{character.Id}' is missing or duplicated.");
                continue;
            }

            int dot = character.Id.LastIndexOf('.');
            if (dot >= 0 && long.TryParse(character.Id.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long number))
            {
                if (number < 1 || number >= party.Ids.NextNumber)
                {
                    context.Error("$.next_character_number", $"The next character number must be greater than the number in '{character.Id}'.");
                }
            }
            else if (!party.Ids.Named.Contains(character.Id))
            {
                context.Error("$.used_character_ids", $"The written or keyed character ID '{character.Id}' is missing from used_character_ids.");
            }
        }

        return party;
    }

    private static void ReadStranded(JsonElement stranded, CampaignParty party, RuleSet rules, StateReadContext context, Func<JsonElement, string, Character?> character)
    {
        if (stranded.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.stranded", "stranded must be an array of { area, x, y, character } entries.");
            return;
        }

        int index = 0;
        foreach (JsonElement entry in stranded.EnumerateArray())
        {
            string at = $"$.stranded[{index}]";
            index++;
            if (entry.ValueKind != JsonValueKind.Object)
            {
                context.Error(at, "Each stranded entry must be an object with area, x, y and character.");
                continue;
            }

            int x = entry.TryGetProperty("x", out JsonElement xEl) && xEl.ValueKind == JsonValueKind.Number && xEl.TryGetInt32(out int xValue) && xValue >= 0 ? xValue : -1;
            int y = entry.TryGetProperty("y", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number && yEl.TryGetInt32(out int yValue) && yValue >= 0 ? yValue : -1;
            if (x < 0)
            {
                context.Error($"{at}.x", "x must be a nonnegative whole number.");
            }

            if (y < 0)
            {
                context.Error($"{at}.y", "y must be a nonnegative whole number.");
            }

            Character? read = null;
            if (!entry.TryGetProperty("character", out JsonElement data))
            {
                context.Error($"{at}.character", "Missing stranded character.");
            }
            else
            {
                read = character(data, $"{at}.character");
            }

            Definition? area = null;
            if (!entry.TryGetProperty("area", out JsonElement areaId) || areaId.ValueKind != JsonValueKind.String)
            {
                context.Error($"{at}.area", "Expected an area ID.");
            }
            else if (rules.Find(DefinitionTypes.Area, areaId.GetString()!, out string? problem) is Definition found)
            {
                area = found;
            }
            else
            {
                context.Dropped($"{at}.area", $"{problem} The character stranded there is lost.");
            }

            if (area is not null && x >= 0 && y >= 0 && read is not null)
            {
                party.Stranded.Add(new StrandedCharacter(read, area, x, y));
            }
        }
    }
}
