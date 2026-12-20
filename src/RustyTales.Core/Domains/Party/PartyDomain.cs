using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The campaign's characters: the party in its marching order, the NPCs who
/// left it, the reserve roster waiting at a tavern, the characters stranded
/// where a wiped party fell, and the member a scene or payment last chose.
/// </summary>
public sealed class CampaignParty
{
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
            new("unequip_ineligible", new BooleanKind(), false, "Whether to move equipment forbidden by the new class to pack (default true)."),
            new("force_unequip_cursed", new BooleanKind(), false, "If true, unequips forbidden cursed items instead of refusing (default false)."),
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
        domain.ClockStep(new ClockStep(ClockPhase.Effects, "party.expire", (context, tick) => Expire(CampaignContext.Of(context), tick.EndMs)));
        domain.ClockJump(new ClockJumpHandler("party.expire", (context, jump) => Expire(CampaignContext.Of(context), jump.ToMs)));
    }

    /// <summary>Ends every party member's conditions whose clock-millisecond timer is at or before <paramref name="nowMs"/>.</summary>
    private static void Expire(CampaignContext context, long nowMs)
    {
        CampaignState campaign = context.Campaign;
        for (int index = 0; index < campaign.Party.Count; index++)
        {
            Character character = campaign.Party[index];
            foreach (Definition condition in character.Durable.ExpireAt(nowMs))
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
    private static readonly string[] Fields = ["members", "absent_npcs", "roster", "stranded", "selected"];

    public override string Id => "party";

    public override int Version => 1;

    public override CampaignParty Create() => new();

    public override void Write(Utf8JsonWriter writer, CampaignParty state)
    {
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
