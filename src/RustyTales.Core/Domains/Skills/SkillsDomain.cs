using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>One tier in a ranked skill's mastery ladder.</summary>
public sealed record SkillTierDef(string Id, string Name, int Rank, int MinLevel);

/// <summary>Class-imposed ranked-skill ceiling for one skill.</summary>
public readonly record struct ClassSkillCap(int MaxTier, int? MaxLevel);

/// <summary>Emitted when a character spends skill points to raise a ranked skill level.</summary>
public sealed record SkillRaisedFact(int Member, string CharacterName, string SkillId, string SkillName, int NewLevel, int Tier, int PointsSpent, int PointsRemaining) : PlayFact
{
    public override string Kind => "skill_raised";

    public override string Describe() =>
        $"{CharacterName} raises {SkillName} to level {NewLevel} (spent {PointsSpent} skill points; {PointsRemaining} left).";
}

/// <summary>Emitted when a teacher teaches a new skill or promotes a character's skill mastery tier.</summary>
public sealed record SkillTaughtFact(int Member, string CharacterName, string SkillId, string SkillName, int Level, int Tier, string TierName, decimal Cost, string? Currency) : PlayFact
{
    public override string Kind => "skill_taught";

    public override string Describe()
    {
        string fee = Cost > 0 && !string.IsNullOrEmpty(Currency)
            ? string.Create(CultureInfo.InvariantCulture, $" for {Cost:0.##} {Currency}")
            : "";
        return $"{CharacterName} achieves {TierName} in {SkillName} (level {Level}){fee}.";
    }
}

/// <summary>Emitted when a character promotes along a branching class promotion ladder.</summary>
public sealed record ClassPromotedFact(int Member, string CharacterName, string FromClass, string ToClass, string ToClassName, IReadOnlyList<Definition> Unequipped) : PlayFact
{
    public override string Kind => "class_promoted";

    public override string Describe() =>
        $"{CharacterName} is promoted to {ToClassName}!{(Unequipped.Count > 0 ? $" Stowed {string.Join(", ", Unequipped.Select(item => item.Name))}." : "")}";
}

/// <summary>
/// First-class ranked/tiered skill RPG domain (#11675): ruleset <c>skill</c> definitions,
/// mastery tier ladders, spendable skill-point pools, class/rank skill ceilings,
/// <c>skill_teacher</c> mastery-upgrade services, and branching <c>promote</c> class ladders.
/// </summary>
public sealed class SkillsDomain : ITalesDomain
{
    public static OpenEventSection TeacherSection { get; } = new("skill_teacher", "skill_teacher");

    private static readonly IReadOnlyList<SkillTierDef> DefaultTiers =
    [
        new("normal", "Normal", 1, 1),
        new("expert", "Expert", 2, 4),
        new("master", "Master", 3, 7),
        new("grandmaster", "Grandmaster", 4, 10),
    ];

    private static readonly ObjectKind TierFieldKind = new(
    [
        new("id", new TextKind(), true, "Tier identifier (e.g. \"normal\", \"expert\", \"master\", \"grandmaster\")."),
        new("name", new TextKind(), true, "Display name."),
        new("rank", new IntegerKind(), true, "Numeric tier rank (>= 1)."),
        new("min_level", new IntegerKind(), true, "Minimum skill level required to promote into this tier."),
    ]);

    private static readonly ObjectKind TeacherOfferFieldKind = new(
    [
        new("skill", new ReferenceKind("skill"), true, "Ranked skill taught or upgraded."),
        new("tier", new ScalarKind(), true, "Target mastery tier ID (e.g. \"normal\", \"expert\", \"master\", \"grandmaster\") or rank integer (>= 1)."),
        new("cost", new NumberKind(), false, "Optional currency fee."),
        new("currency", new ReferenceKind("currency"), false, "Currency charged when cost > 0."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional quest/flag/stat prerequisite guard."),
    ]);

    public static DefinitionType SkillType { get; } = new(
        "skill",
        "A ranked/tiered character skill (level + mastery tier) raised with spendable skill points and promoted at master teachers.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("category", new TextKind(), false, "Optional category grouping (e.g. \"weapon\", \"armour\", \"magic\", \"misc\")."),
            new("tiers", new ListKind(TierFieldKind), false, "Optional custom mastery tier ladder overriding advancement.skills.tiers."),
            new("raise_cost", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Skill), false, "Optional point cost expression to raise this skill by 1 level (default advancement.skills.raise_cost or \"skill.level + 1\")."),
            new("max_level", new IntegerKind(), false, "Optional global maximum skill level."),
            new("description", new TextKind(), false, "Optional rules description."),
        ],
        """{ "type": "skill", "id": "sword", "name": "Sword", "category": "weapon", "raise_cost": "skill.level + 1", "max_level": 60 }""");

    public static DefinitionType TeacherEventKind { get; } = new(
        "skill_teacher",
        "Opens a master teacher or skill guild service that teaches new skills (Normal tier) or upgrades mastery tiers (Expert/Master/Grandmaster), gating by required skill level, class ceiling, quest/flag guard, and fee.",
        [
            new("text", new TextKind(), true, "The teacher's greeting."),
            new("skill", new ReferenceKind("skill"), false, "Single-offer skill taught (give skill+tier or offers)."),
            new("tier", new ScalarKind(), false, "Single-offer target tier ID or numeric rank."),
            new("cost", new NumberKind(), false, "Single-offer currency fee."),
            new("currency", new ReferenceKind("currency"), false, "Single-offer currency."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional single-offer quest/flag/stat prerequisite guard."),
            new("offers", new ListKind(TeacherOfferFieldKind), false, "Multi-offer list of skills/tiers taught by this teacher or guild."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "sword_expert", "kind": "skill_teacher", "text": "Ready for Expert Swordsmanship?", "skill": "rules:sword", "tier": "expert", "cost": 500, "currency": "rules:gold" }""");

    public static DefinitionType PromoteEventKind { get; } = new(
        "promote",
        "Promotes eligible party members along a branching class promotion ladder (from -> to), enforcing optional quest/flag guards, fees, and irreversible exclusive path splits.",
        [
            new("text", new TextKind(), true, "Ceremony narration."),
            new("from", new ReferenceKind("class"), true, "Required current class."),
            new("to", new ReferenceKind("class"), true, "Promoted target class."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional quest/flag/stat prerequisite guard."),
            new("cost", new NumberKind(), false, "Optional currency fee."),
            new("currency", new ReferenceKind("currency"), false, "Currency charged when cost > 0."),
            new("member", new IntegerKind(), false, "Optional 1-based party member index; omit to promote every eligible member."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "knight_promo", "kind": "promote", "text": "You are knighted a Cavalier!", "from": "rules:knight", "to": "rules:cavalier" }""");

    public static DefinitionType RaiseSkillOp { get; } = new(
        "raise_skill",
        "Spends skill points on a party member to raise a learned ranked skill by 1 or more levels.",
        [
            new("member", new IntegerKind(), true, "1-based party member number."),
            new("skill", new TextKind(), true, "Local or qualified skill ID."),
            new("ranks", new IntegerKind(), false, "Levels to raise (default 1)."),
        ],
        """{ "op": "raise_skill", "member": 1, "skill": "sword", "ranks": 1 }""");

    public static DefinitionType TeachSkillOp { get; } = new(
        "teach_skill",
        "Teaches a ranked skill or promotes its mastery tier on a party member, enforcing class ceiling and min level.",
        [
            new("member", new IntegerKind(), true, "1-based party member number."),
            new("skill", new TextKind(), true, "Local or qualified skill ID."),
            new("tier", new ScalarKind(), true, "Target tier ID or rank integer."),
        ],
        """{ "op": "teach_skill", "member": 1, "skill": "sword", "tier": "expert" }""");

    public static DefinitionType PromoteClassOp { get; } = new(
        "promote_class",
        "Promotes a party member along their class's branching promotion ladder.",
        [
            new("member", new IntegerKind(), true, "1-based party member number."),
            new("to", new TextKind(), true, "Target promoted class ID."),
        ],
        """{ "op": "promote_class", "member": 1, "to": "cavalier" }""");

    public static DefinitionType GrantSkillPointsOp { get; } = new(
        "grant_skill_points",
        "Adds spendable ranked-skill points to a party member.",
        [
            new("member", new IntegerKind(), true, "1-based party member number."),
            new("amount", new IntegerKind(), true, "Positive skill points to grant."),
        ],
        """{ "op": "grant_skill_points", "member": 1, "amount": 5 }""");

    public static DefinitionType SetRankedSkillOp { get; } = new(
        "set_ranked_skill",
        "Sets or adjusts a party member's ranked skill level and optional mastery tier directly from TypeScript (removing the skill when level <= 0).",
        [
            new("member", new TextKind(), true, "Party member stable ID, name, or 1-based index."),
            new("skill", new TextKind(), true, "Ranked skill ID."),
            new("level", new IntegerKind(), false, "Absolute skill level to set (<= 0 removes the skill). Mutually exclusive with delta."),
            new("delta", new IntegerKind(), false, "Signed delta added to the current skill level (defaults to 0 when omitted)."),
            new("tier", new IntegerKind(), false, "Optional mastery tier rank (>= 1; defaults to current tier or 1)."),
        ],
        """{ "op": "set_ranked_skill", "member": "aria", "skill": "sword", "delta": 5 }""");

    public string Id => "skills";

    public string Description => "Ranked skills with mastery tiers, spendable skill-point pools, class/rank skill ceilings, master-teacher upgrades, and branching class promotion ladders.";

    public static OpenEvent TeacherStateOf(DomainState state) => state.Get(TeacherSection);

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(SkillType);
        domain.SetCheck("skills", CheckSkills);
        domain.StateSection(TeacherSection);
        domain.Kind(new DefinitionKind("event", TeacherEventKind, OpenTeacher));
        domain.Kind(new DefinitionKind("event", PromoteEventKind, RunPromoteEvent));
        domain.Command(new SkillsListCommand());
        domain.Command(new SkillRaiseCommand());
        domain.Command(new TeachCommand());
        domain.Command(new PromoteCommand());
        domain.Gate(new CommandGate(
            "skill_teacher",
            "Skill Teacher",
            ["teach", "skills"],
            _ => "leave the skill teacher first, or use teach <member> [skill].",
            state => TeacherStateOf(state).Open,
            state => TeacherStateOf(state).Open = null,
            LeaveTeacher,
            context => ShowTeacher(CampaignContext.Of(context))));
        domain.ScriptOperation(new ScriptOperation(RaiseSkillOp, ApplyRaiseSkillOp));
        domain.ScriptOperation(new ScriptOperation(TeachSkillOp, ApplyTeachSkillOp));
        domain.ScriptOperation(new ScriptOperation(PromoteClassOp, ApplyPromoteClassOp));
        domain.ScriptOperation(new ScriptOperation(GrantSkillPointsOp, ApplyGrantSkillPointsOp));
        domain.ScriptOperation(new ScriptOperation(SetRankedSkillOp, ApplySetRankedSkillOp));
        domain.ProjectionSlice(new ProjectionSlice("skills", Project));
        domain.Fact("skill_raised", "A character spent skill points to raise a ranked skill level.");
        domain.Fact("skill_taught", "A character learned a skill or advanced to a higher mastery tier.");
        domain.Fact("class_promoted", "A character promoted along a branching class promotion ladder.");
    }

    /// <summary>Resolves the ordered mastery tier ladder for <paramref name="skill"/>.</summary>
    public static IReadOnlyList<SkillTierDef> TiersOf(RuleSet rules, Definition? skill)
    {
        if (skill is not null && skill.Json.TryGetProperty("tiers", out JsonElement ownTiers) && ownTiers.GetArrayLength() > 0)
        {
            return ParseTiers(ownTiers);
        }

        if (rules.Advancement is Definition adv
            && adv.Json.TryGetProperty("skills", out JsonElement advSkills)
            && advSkills.TryGetProperty("tiers", out JsonElement advTiers)
            && advTiers.GetArrayLength() > 0)
        {
            return ParseTiers(advTiers);
        }

        return DefaultTiers;
    }

    public static SkillTierDef? ResolveTier(IReadOnlyList<SkillTierDef> tiers, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int rank))
        {
            return tiers.FirstOrDefault(t => t.Rank == rank);
        }

        if (value.ValueKind == JsonValueKind.String && value.GetString() is string text)
        {
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedRank))
            {
                return tiers.FirstOrDefault(t => t.Rank == parsedRank);
            }

            return tiers.FirstOrDefault(t =>
                string.Equals(t.Id, text, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Name, text, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    public static SkillTierDef? ResolveTierByToken(IReadOnlyList<SkillTierDef> tiers, string token)
    {
        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rank))
        {
            return tiers.FirstOrDefault(t => t.Rank == rank);
        }

        return tiers.FirstOrDefault(t =>
            string.Equals(t.Id, token, StringComparison.OrdinalIgnoreCase)
            || string.Equals(t.Name, token, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Resolves the character's class/rank skill ceiling for <paramref name="skill"/>.</summary>
    public static ClassSkillCap CeilingFor(RuleSet rules, Character character, Definition skill)
    {
        IReadOnlyList<SkillTierDef> tiers = TiersOf(rules, skill);
        int highestTier = tiers.Count > 0 ? tiers.Max(t => t.Rank) : 4;
        int? globalMaxLevel = skill.Json.TryGetProperty("max_level", out JsonElement ml) ? ml.GetInt32() : null;

        List<Definition> activeClasses = character.AdvancingClasses();
        if (activeClasses.Count == 0 && character.Class is Definition first)
        {
            activeClasses = [first];
        }

        bool anyClassDeclaresCaps = activeClasses.Any(cls => cls.Json.TryGetProperty("skill_caps", out _));
        if (!anyClassDeclaresCaps)
        {
            return new ClassSkillCap(highestTier, globalMaxLevel);
        }

        int bestTier = 0;
        int? bestLevel = null;
        bool hasUnboundedLevel = false;
        foreach (Definition cls in activeClasses)
        {
            if (!cls.Json.TryGetProperty("skill_caps", out JsonElement caps))
            {
                bestTier = highestTier;
                hasUnboundedLevel = true;
                continue;
            }

            JsonElement capEl = default;
            if (!caps.TryGetProperty(skill.Id, out capEl) && !caps.TryGetProperty(skill.QualifiedId, out capEl))
            {
                continue;
            }

            int capTier = ParseCapTier(tiers, capEl.GetProperty("max_tier"));
            if (capTier > bestTier)
            {
                bestTier = capTier;
            }

            if (capEl.TryGetProperty("max_level", out JsonElement cml))
            {
                int lv = cml.GetInt32();
                bestLevel = bestLevel is int cur ? Math.Max(cur, lv) : lv;
            }
            else
            {
                hasUnboundedLevel = true;
            }
        }

        int? effectiveLevel = hasUnboundedLevel ? globalMaxLevel : (globalMaxLevel is int g && bestLevel is int b ? Math.Min(g, b) : bestLevel ?? globalMaxLevel);
        return new ClassSkillCap(bestTier, effectiveLevel);
    }

    public static int RaiseCostFor(RuleSet rules, Character character, Definition skill, RankedSkill current)
    {
        Evaluator evaluator = new(rules, null);
        Scope scope = new(character.ToCreature(), null, Skill: current);
        if (rules.TryExpression(skill, "$.raise_cost", out CompiledExpression? ownExpr))
        {
            return Math.Max(1, (int)Math.Ceiling(evaluator.Evaluate(ownExpr!, scope).Number));
        }

        if (rules.Advancement is Definition adv && rules.TryExpression(adv, "$.skills.raise_cost", out CompiledExpression? advExpr))
        {
            return Math.Max(1, (int)Math.Ceiling(evaluator.Evaluate(advExpr!, scope).Number));
        }

        return Math.Max(1, current.Level + 1);
    }

    public static Definition? FindSkill(RuleSet rules, string token)
    {
        return rules.Find(SkillType, token, out _)
            ?? rules.OfType(SkillType).FirstOrDefault(s =>
                string.Equals(s.Id, token, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Name, token, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Spends skill points to raise a learned ranked skill by <paramref name="ranks"/> levels.</summary>
    public static bool RaiseSkill(CampaignRunner runner, int member, string skillToken, int ranks, List<PlayFact> facts)
    {
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;
        if (member < 1 || member > state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {state.Party.Count}."));
            return false;
        }

        if (ranks < 1)
        {
            facts.Add(new RefusedFact("Ranks to raise must be at least 1."));
            return false;
        }

        if (FindSkill(rules, skillToken) is not Definition skill)
        {
            facts.Add(new RefusedFact($"Unknown skill '{skillToken}'."));
            return false;
        }

        Character character = state.Party[member - 1];
        if (!character.RankedSkills.TryGetValue(skill.Id, out RankedSkill? current))
        {
            facts.Add(new RefusedFact($"{character.Name} has not learned {skill.Name} yet; visit a skill teacher first."));
            return false;
        }

        ClassSkillCap cap = CeilingFor(rules, character, skill);
        if (cap.MaxTier <= 0)
        {
            facts.Add(new RefusedFact($"{character.Name}'s class cannot advance {skill.Name}."));
            return false;
        }

        int totalCost = 0;
        RankedSkill probe = current;
        for (int i = 0; i < ranks; i++)
        {
            if (cap.MaxLevel is int maxLv && probe.Level + 1 > maxLv)
            {
                facts.Add(new RefusedFact($"{character.Name} has already reached the {skill.Name} ceiling of level {maxLv}."));
                return false;
            }

            totalCost = checked(totalCost + RaiseCostFor(rules, character, skill, probe));
            probe = probe with { Level = probe.Level + 1 };
        }

        if (character.SkillPoints < totalCost)
        {
            facts.Add(new RefusedFact($"{character.Name} needs {totalCost} skill points to raise {skill.Name} to level {probe.Level}, but only has {character.SkillPoints}."));
            return false;
        }

        character.SkillPoints -= totalCost;
        character.RankedSkills[skill.Id] = probe;
        facts.Add(new SkillRaisedFact(member, character.Name, skill.Id, skill.Name, probe.Level, probe.Tier, totalCost, character.SkillPoints));
        return true;
    }

    /// <summary>Teaches a new skill (tier 1) or promotes mastery tier on <paramref name="member"/>.</summary>
    public static bool TeachSkill(
        CampaignRunner runner,
        int member,
        Definition skill,
        SkillTierDef targetTier,
        decimal cost,
        Definition? currency,
        Definition? guardOwner,
        string? guardPath,
        List<PlayFact> facts)
    {
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;
        if (member < 1 || member > state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {state.Party.Count}."));
            return false;
        }

        Character character = state.Party[member - 1];
        IReadOnlyList<SkillTierDef> tiers = TiersOf(rules, skill);
        ClassSkillCap cap = CeilingFor(rules, character, skill);
        if (targetTier.Rank > cap.MaxTier)
        {
            string capName = cap.MaxTier <= 0
                ? "none"
                : tiers.FirstOrDefault(t => t.Rank == cap.MaxTier)?.Name ?? $"tier {cap.MaxTier}";
            facts.Add(new RefusedFact($"{character.Name}'s class ceiling for {skill.Name} is {capName}; cannot learn {targetTier.Name}."));
            return false;
        }

        if (guardOwner is not null && guardPath is not null && rules.TryExpression(guardOwner, guardPath, out CompiledExpression? guardExpr))
        {
            Scope scope = runner.Operations.Scope(character.ToCreature());
            if (!new Evaluator(rules, null).Evaluate(guardExpr!, scope).Boolean)
            {
                facts.Add(new RefusedFact($"{character.Name} does not yet meet the requirements for {targetTier.Name} {skill.Name}."));
                return false;
            }
        }

        character.RankedSkills.TryGetValue(skill.Id, out RankedSkill? current);
        if (targetTier.Rank == 1)
        {
            if (current is not null)
            {
                facts.Add(new RefusedFact($"{character.Name} already knows {skill.Name}."));
                return false;
            }
        }
        else
        {
            if (current is null)
            {
                facts.Add(new RefusedFact($"{character.Name} must learn {skill.Name} before training {targetTier.Name}."));
                return false;
            }

            if (current.Tier >= targetTier.Rank)
            {
                facts.Add(new RefusedFact($"{character.Name} already holds {targetTier.Name} (or higher) in {skill.Name}."));
                return false;
            }

            if (current.Tier != targetTier.Rank - 1)
            {
                string prevName = tiers.FirstOrDefault(t => t.Rank == targetTier.Rank - 1)?.Name ?? $"tier {targetTier.Rank - 1}";
                facts.Add(new RefusedFact($"{character.Name} must achieve {prevName} in {skill.Name} before training {targetTier.Name}."));
                return false;
            }

            if (current.Level < targetTier.MinLevel)
            {
                facts.Add(new RefusedFact($"{character.Name} needs {skill.Name} level {targetTier.MinLevel} for {targetTier.Name} (currently level {current.Level})."));
                return false;
            }
        }

        if (cost > 0 && currency is not null)
        {
            if (!CurrencyLedger.CanPay(state.Party, currency.Id, cost, rules.CurrencyExchange))
            {
                facts.Add(new RefusedFact(string.Create(CultureInfo.InvariantCulture, $"The party needs {cost:0.##} {currency.Name.ToLowerInvariant()} for {targetTier.Name} {skill.Name}.")));
                return false;
            }

            CurrencyLedger.Pay(state.Party, currency.Id, cost, rules.CurrencyExchange);
        }

        RankedSkill updated = current is null
            ? new RankedSkill(Math.Max(1, targetTier.MinLevel), targetTier.Rank)
            : current with { Tier = targetTier.Rank };
        character.RankedSkills[skill.Id] = updated;
        facts.Add(new SkillTaughtFact(member, character.Name, skill.Id, skill.Name, updated.Level, updated.Tier, targetTier.Name, cost, currency?.Name.ToLowerInvariant()));
        return true;
    }

    /// <summary>Promotes <paramref name="member"/> along a branching class promotion ladder to <paramref name="targetClass"/>.</summary>
    public static bool PromoteClass(
        CampaignRunner runner,
        int member,
        Definition targetClass,
        Definition? eventOverride,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;
        if (member < 1 || member > state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {state.Party.Count}."));
            return false;
        }

        Character character = state.Party[member - 1];
        Definition? currentClass = character.AdvancingClasses().FirstOrDefault() ?? character.Class;
        if (currentClass is null)
        {
            facts.Add(new RefusedFact($"{character.Name} has no class to promote."));
            return false;
        }

        if (currentClass == targetClass)
        {
            facts.Add(new RefusedFact($"{character.Name} is already a {targetClass.Name}."));
            return false;
        }

        // Locate promotion rule on currentClass.promotions[] (or fallback to explicit event from->to).
        JsonElement promoRule = default;
        string? promoPath = null;
        if (currentClass.Json.TryGetProperty("promotions", out JsonElement promos))
        {
            for (int i = 0; i < promos.GetArrayLength(); i++)
            {
                if (rules.Reference(currentClass, $"$.promotions[{i}].to") == targetClass)
                {
                    promoRule = promos[i];
                    promoPath = $"$.promotions[{i}]";
                    break;
                }
            }
        }

        if (promoRule.ValueKind == JsonValueKind.Undefined && eventOverride is null)
        {
            facts.Add(new RefusedFact($"{currentClass.Name} cannot promote directly to {targetClass.Name}."));
            return false;
        }

        if (eventOverride is not null)
        {
            Definition expectedFrom = rules.Reference(eventOverride, "$.from");
            if (currentClass != expectedFrom)
            {
                facts.Add(new RefusedFact($"{character.Name} is a {currentClass.Name}, not a {expectedFrom.Name}."));
                return false;
            }
        }

        // Enforce irreversible branching path splits: cannot re-enter an already taken promotion or switch across exclusive_group branches.
        if (character.PromotionHistory.Contains(targetClass.QualifiedId, StringComparer.Ordinal))
        {
            facts.Add(new RefusedFact($"{character.Name} has already completed promotion to {targetClass.Name}."));
            return false;
        }

        if (promoRule.ValueKind == JsonValueKind.Object
            && promoRule.TryGetProperty("exclusive_group", out JsonElement groupEl)
            && groupEl.GetString() is string exclusiveGroup
            && !string.IsNullOrWhiteSpace(exclusiveGroup))
        {
            HashSet<string> groupTargets = FindExclusiveGroupTargets(rules, exclusiveGroup);
            if (character.PromotionHistory.Any(h => groupTargets.Contains(h)))
            {
                facts.Add(new RefusedFact($"{character.Name} has already committed to an exclusive branch in '{exclusiveGroup}' and cannot switch to {targetClass.Name}."));
                return false;
            }
        }

        // Evaluate prerequisite guard (eventOverride.when and/or class promotion rule.when).
        Evaluator evaluator = new(rules, null);
        Scope scope = runner.Operations.Scope(character.ToCreature());
        if (promoPath is not null && rules.TryExpression(currentClass, $"{promoPath}.when", out CompiledExpression? classWhen)
            && !evaluator.Evaluate(classWhen!, scope).Boolean)
        {
            facts.Add(new RefusedFact($"{character.Name} has not met the prerequisites to promote to {targetClass.Name}."));
            return false;
        }

        if (eventOverride is not null && rules.TryExpression(eventOverride, "$.when", out CompiledExpression? evtWhen)
            && !evaluator.Evaluate(evtWhen!, scope).Boolean)
        {
            facts.Add(new RefusedFact($"{character.Name} has not met the quest requirements to promote to {targetClass.Name}."));
            return false;
        }

        if (runner.Advancement.RefusesClassChange(member, currentClass, targetClass, promotion: true, dice, facts))
        {
            return false;
        }

        // Gear the new class can't wear is put away; a cursed piece refuses the promotion before anything is paid.
        Character promoted = character.Copy();
        Promote(promoted, currentClass, targetClass);
        List<ModuleDiagnostic> problems = [];
        if (CharacterMutations.GearToStow(rules, character, promoted, targetClass, allNonCursed: false, forceCursed: false, problems) is not List<int> stowed)
        {
            facts.Add(new RefusedFact(problems[0].Message));
            return false;
        }

        // Fee check (event cost overrides class promotion cost when given).
        decimal cost = 0m;
        Definition? currency = null;
        if (eventOverride is not null && eventOverride.Json.TryGetProperty("cost", out JsonElement evtCost))
        {
            cost = evtCost.GetDecimal();
            if (cost > 0 && eventOverride.Json.TryGetProperty("currency", out _))
            {
                currency = rules.Reference(eventOverride, "$.currency");
            }
        }
        else if (promoRule.ValueKind == JsonValueKind.Object && promoRule.TryGetProperty("cost", out JsonElement clsCost))
        {
            cost = clsCost.GetDecimal();
            if (cost > 0 && promoRule.TryGetProperty("currency", out _))
            {
                currency = rules.Reference(currentClass, $"{promoPath}.currency");
            }
        }

        if (cost > 0 && currency is not null)
        {
            if (!CurrencyLedger.CanPay(state.Party, currency.Id, cost, rules.CurrencyExchange))
            {
                facts.Add(new RefusedFact(string.Create(CultureInfo.InvariantCulture, $"The party needs {cost:0.##} {currency.Name.ToLowerInvariant()} to promote to {targetClass.Name}.")));
                return false;
            }

            CurrencyLedger.Pay(state.Party, currency.Id, cost, rules.CurrencyExchange);
        }

        // Apply promotion cleanly across character levels & lineage history.
        if (character.PromotionHistory.Count == 0)
        {
            character.PromotionHistory.Add(currentClass.QualifiedId);
        }

        character.PromotionHistory.Add(targetClass.QualifiedId);
        Promote(character, currentClass, targetClass);

        if (promoRule.ValueKind == JsonValueKind.Object && promoRule.TryGetProperty("text", out JsonElement promoText) && !string.IsNullOrWhiteSpace(promoText.GetString()))
        {
            facts.Add(new TextFact(promoText.GetString()!));
        }

        List<Definition> unequipped = CharacterMutations.StowGear(character, stowed, runner.Packs.Shared ? state.Inventory : character.Pack, runner.Packs.Columns, runner.Packs.Spaces);
        runner.Advancement.ClassChanged(member, currentClass, targetClass, character.Level, character.Experience, promotion: true, unequipped, forceUnequipCursed: false, dice, facts);
        facts.Add(new ClassPromotedFact(member, character.Name, currentClass.QualifiedId, targetClass.QualifiedId, targetClass.Name, unequipped));
        return true;
    }

    /// <summary>Turns every level of one class into the other, with its experience.</summary>
    private static void Promote(Character character, Definition from, Definition to)
    {
        for (int i = 0; i < character.Levels.Count; i++)
        {
            if (character.Levels[i].Class == from)
            {
                character.Levels[i] = character.Levels[i] with { Class = to };
            }
        }

        if (character.ClassExperience.Remove(from, out decimal exp))
        {
            character.ClassExperience[to] = character.ClassExperience.GetValueOrDefault(to) + exp;
        }
    }

    private static HashSet<string> FindExclusiveGroupTargets(RuleSet rules, string groupName)
    {
        HashSet<string> targets = new(StringComparer.Ordinal);
        foreach (Definition cls in rules.OfType(DefinitionTypes.Class))
        {
            if (!cls.Json.TryGetProperty("promotions", out JsonElement promos))
            {
                continue;
            }

            for (int i = 0; i < promos.GetArrayLength(); i++)
            {
                if (promos[i].TryGetProperty("exclusive_group", out JsonElement g)
                    && string.Equals(g.GetString(), groupName, StringComparison.Ordinal))
                {
                    targets.Add(rules.Reference(cls, $"$.promotions[{i}].to").QualifiedId);
                }
            }
        }

        return targets;
    }

    private static List<SkillTierDef> ParseTiers(JsonElement array)
    {
        List<SkillTierDef> list = [];
        foreach (JsonElement item in array.EnumerateArray())
        {
            list.Add(new SkillTierDef(
                item.GetProperty("id").GetString()!,
                item.GetProperty("name").GetString()!,
                item.GetProperty("rank").GetInt32(),
                item.GetProperty("min_level").GetInt32()));
        }

        list.Sort((a, b) => a.Rank.CompareTo(b.Rank));
        return list;
    }

    private static int ParseCapTier(IReadOnlyList<SkillTierDef> tiers, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int numeric))
        {
            return Math.Max(0, numeric);
        }

        if (value.ValueKind == JsonValueKind.String && value.GetString() is string text)
        {
            if (string.Equals(text, "none", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            return ResolveTierByToken(tiers, text)?.Rank ?? 0;
        }

        return 0;
    }

    private static void CheckSkills(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        void Error(Definition def, string rule, string path, string message)
        {
            (string module, string file, string jsonPath) = def.DiagnosticLocation(path);
            report(new ModuleDiagnostic(rule, message, module, file, jsonPath));
        }

        foreach (Definition evt in rules.OfType(DefinitionTypes.Event).Where(e => e.Json.GetProperty("kind").GetString() == TeacherEventKind.Name))
        {
            bool hasSingle = evt.Json.TryGetProperty("skill", out _) && evt.Json.TryGetProperty("tier", out _);
            bool hasOffers = evt.Json.TryGetProperty("offers", out JsonElement offers) && offers.GetArrayLength() > 0;
            if (!hasSingle && !hasOffers)
            {
                Error(evt, "event.skill_teacher", "$", "A skill_teacher event needs either \"skill\" + \"tier\" or a non-empty \"offers\" array.");
            }
        }
    }

    private static IDefinition? OpenTeacher(DomainContext context, IDefinition definition)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        TeacherStateOf(campaign.State).Open = (Definition)definition;
        ShowTeacher(campaign);
        return null;
    }

    private static void ShowTeacher(CampaignContext campaign)
    {
        if (TeacherStateOf(campaign.State).Open is not Definition teacher)
        {
            return;
        }

        List<string> offersDesc = [];
        foreach (TeacherOffer offer in OffersOf(campaign.Rules, teacher))
        {
            string fee = offer.Cost > 0 && offer.Currency is not null
                ? string.Create(CultureInfo.InvariantCulture, $" ({offer.Cost:0.##} {offer.Currency.Name.ToLowerInvariant()})")
                : "";
            offersDesc.Add($"{offer.Skill.Name} [{offer.Tier.Name}]{fee}");
        }

        campaign.Emit(new TextFact($"{teacher.Json.GetProperty("text").GetString()} Offers: {string.Join(", ", offersDesc)}. Commands: teach <member> [skill], leave."));
    }

    private static void LeaveTeacher(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        OpenEvent state = TeacherStateOf(context.State);
        Definition teacher = state.Open!;
        state.Open = null;
        context.Emit(new TextFact("The party leaves the skill teacher."));
        if (campaign.Next(teacher, "$.next") is Definition next)
        {
            campaign.RunChain(next);
        }

        campaign.EnsureEmptyPartyWipeFallback();
    }

    private static IDefinition? RunPromoteEvent(DomainContext context, IDefinition definition)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition evt = (Definition)definition;
        if (evt.Json.TryGetProperty("text", out JsonElement textEl))
        {
            campaign.Emit(new TextFact(textEl.GetString()!));
        }

        Definition fromClass = campaign.Rules.Reference(evt, "$.from");
        Definition toClass = campaign.Rules.Reference(evt, "$.to");
        if (evt.Json.TryGetProperty("member", out JsonElement memberEl))
        {
            PromoteClass(campaign.Runner, memberEl.GetInt32(), toClass, evt, campaign.Dice, campaign.FactSink);
        }
        else
        {
            bool anyPromoted = false;
            for (int i = 0; i < campaign.Campaign.Party.Count; i++)
            {
                Character c = campaign.Campaign.Party[i];
                Definition? active = c.AdvancingClasses().FirstOrDefault() ?? c.Class;
                if (active == fromClass)
                {
                    anyPromoted |= PromoteClass(campaign.Runner, i + 1, toClass, evt, campaign.Dice, campaign.FactSink);
                }
            }

            if (!anyPromoted && campaign.FactSink.All(f => f is not RefusedFact))
            {
                campaign.Emit(new TextFact($"No party member is currently a {fromClass.Name} eligible for {toClass.Name}."));
            }
        }

        return campaign.Runner.Chain.Next(evt, "$.next");
    }

    private sealed record TeacherOffer(Definition Skill, SkillTierDef Tier, decimal Cost, Definition? Currency, string? GuardPath);

    private static List<TeacherOffer> OffersOf(RuleSet rules, Definition teacher)
    {
        List<TeacherOffer> list = [];
        if (teacher.Json.TryGetProperty("skill", out _) && teacher.Json.TryGetProperty("tier", out JsonElement tierEl))
        {
            Definition skill = rules.Reference(teacher, "$.skill");
            SkillTierDef? tier = ResolveTier(TiersOf(rules, skill), tierEl);
            if (tier is not null)
            {
                decimal cost = teacher.Json.TryGetProperty("cost", out JsonElement c) ? c.GetDecimal() : 0m;
                Definition? currency = teacher.Json.TryGetProperty("currency", out _) ? rules.Reference(teacher, "$.currency") : null;
                string? guard = teacher.Json.TryGetProperty("when", out _) ? "$.when" : null;
                list.Add(new TeacherOffer(skill, tier, cost, currency, guard));
            }
        }

        if (teacher.Json.TryGetProperty("offers", out JsonElement offers))
        {
            for (int i = 0; i < offers.GetArrayLength(); i++)
            {
                JsonElement item = offers[i];
                Definition skill = rules.Reference(teacher, $"$.offers[{i}].skill");
                SkillTierDef? tier = ResolveTier(TiersOf(rules, skill), item.GetProperty("tier"));
                if (tier is null)
                {
                    continue;
                }

                decimal cost = item.TryGetProperty("cost", out JsonElement c) ? c.GetDecimal() : 0m;
                Definition? currency = item.TryGetProperty("currency", out _) ? rules.Reference(teacher, $"$.offers[{i}].currency") : null;
                string? guard = item.TryGetProperty("when", out _) ? $"$.offers[{i}].when" : null;
                list.Add(new TeacherOffer(skill, tier, cost, currency, guard));
            }
        }

        return list;
    }

    private static void ApplyRaiseSkillOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = json.GetProperty("member").GetInt32();
        string skill = json.GetProperty("skill").GetString()!;
        int ranks = json.TryGetProperty("ranks", out JsonElement r) ? r.GetInt32() : 1;
        List<PlayFact> local = [];
        if (!RaiseSkill(campaign.Runner, member, skill, ranks, local))
        {
            throw new ScriptRefusedException(local.OfType<RefusedFact>().FirstOrDefault()?.Reason ?? "Could not raise skill.");
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyTeachSkillOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = json.GetProperty("member").GetInt32();
        string skillToken = json.GetProperty("skill").GetString()!;
        Definition skill = FindSkill(campaign.Rules, skillToken)
            ?? throw new ScriptValueException($"teach_skill names unknown skill '{skillToken}'");
        SkillTierDef tier = ResolveTier(TiersOf(campaign.Rules, skill), json.GetProperty("tier"))
            ?? throw new ScriptValueException($"teach_skill names unknown tier for '{skillToken}'");
        List<PlayFact> local = [];
        if (!TeachSkill(campaign.Runner, member, skill, tier, 0m, null, null, null, local))
        {
            throw new ScriptRefusedException(local.OfType<RefusedFact>().FirstOrDefault()?.Reason ?? "Could not teach skill.");
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyPromoteClassOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = json.GetProperty("member").GetInt32();
        string toToken = json.GetProperty("to").GetString()!;
        Definition target = campaign.Rules.Find(DefinitionTypes.Class, toToken, out _)
            ?? throw new ScriptValueException($"promote_class names unknown class '{toToken}'");
        List<PlayFact> local = [];
        if (!PromoteClass(campaign.Runner, member, target, null, campaign.Dice, local))
        {
            throw new ScriptRefusedException(local.OfType<RefusedFact>().FirstOrDefault()?.Reason ?? "Could not promote class.");
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyGrantSkillPointsOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = json.GetProperty("member").GetInt32();
        int amount = json.GetProperty("amount").GetInt32();
        if (member < 1 || member > campaign.Campaign.Party.Count || amount <= 0)
        {
            throw new ScriptValueException("grant_skill_points needs a valid 1-based member and positive amount");
        }

        campaign.Campaign.Party[member - 1].SkillPoints = checked(campaign.Campaign.Party[member - 1].SkillPoints + amount);
    }

    private static void ApplySetRankedSkillOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string memberToken = json.TryGetProperty("member", out JsonElement mEl)
            ? mEl.ValueKind switch
            {
                JsonValueKind.String => mEl.GetString() ?? "",
                JsonValueKind.Number => mEl.GetRawText(),
                _ => throw new ScriptValueException("set_ranked_skill needs member as a character ID, name, or 1-based index"),
            }
            : throw new ScriptValueException("set_ranked_skill needs member");
        if (!CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, memberToken, out int member)
            || member < 1
            || member > campaign.Campaign.Party.Count)
        {
            throw new ScriptValueException($"set_ranked_skill could not resolve party member \"{memberToken}\"");
        }

        if (!json.TryGetProperty("skill", out JsonElement skEl) || skEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(skEl.GetString()))
        {
            throw new ScriptValueException("set_ranked_skill needs a non-empty skill ID");
        }

        string skillId = skEl.GetString()!.Trim();
        Character character = campaign.Campaign.Party[member - 1];
        character.RankedSkills.TryGetValue(skillId, out RankedSkill? current);
        int currentLevel = current?.Level ?? 0;
        int currentTier = current?.Tier ?? 1;
        int nextLevel;
        if (json.TryGetProperty("level", out JsonElement lvlEl) && lvlEl.ValueKind == JsonValueKind.Number)
        {
            nextLevel = lvlEl.GetInt32();
        }
        else if (json.TryGetProperty("delta", out JsonElement deltaEl) && deltaEl.ValueKind == JsonValueKind.Number)
        {
            nextLevel = currentLevel + deltaEl.GetInt32();
        }
        else
        {
            throw new ScriptValueException("set_ranked_skill needs either \"level\" or \"delta\"");
        }

        int nextTier = json.TryGetProperty("tier", out JsonElement tierEl) && tierEl.ValueKind == JsonValueKind.Number
            ? Math.Max(1, tierEl.GetInt32())
            : currentTier;

        if (nextLevel <= 0)
        {
            character.RankedSkills.Remove(skillId);
        }
        else
        {
            character.RankedSkills[skillId] = new RankedSkill(nextLevel, nextTier);
        }
    }

    private static JsonNode? Project(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        RuleSet rules = campaign.Rules;
        List<Definition> catalog = rules.OfType(SkillType).ToList();
        if (catalog.Count == 0 && campaign.Campaign.Party.All(m => m.SkillPoints == 0 && m.RankedSkills.Count == 0 && m.PromotionHistory.Count == 0))
        {
            return null;
        }

        JsonArray members = [];
        for (int i = 0; i < campaign.Campaign.Party.Count; i++)
        {
            Character c = campaign.Campaign.Party[i];
            JsonArray skillsArr = [];
            foreach ((string skillId, RankedSkill entry) in c.RankedSkills.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                Definition? skillDef = FindSkill(rules, skillId);
                IReadOnlyList<SkillTierDef> tiers = TiersOf(rules, skillDef);
                string tierName = tiers.FirstOrDefault(t => t.Rank == entry.Tier)?.Name ?? $"Tier {entry.Tier}";
                int nextCost = skillDef is not null ? RaiseCostFor(rules, c, skillDef, entry) : entry.Level + 1;
                ClassSkillCap cap = skillDef is not null ? CeilingFor(rules, c, skillDef) : new ClassSkillCap(4, null);
                skillsArr.Add((JsonNode?)new JsonObject
                {
                    ["id"] = skillId,
                    ["name"] = skillDef?.Name ?? skillId,
                    ["level"] = entry.Level,
                    ["tier"] = entry.Tier,
                    ["tier_name"] = tierName,
                    ["max_tier"] = cap.MaxTier,
                    ["max_level"] = cap.MaxLevel,
                    ["next_cost"] = nextCost,
                });
            }

            JsonArray promosArr = [];
            foreach (string p in c.PromotionHistory)
            {
                promosArr.Add((JsonNode?)p);
            }

            string? className = c.Class?.Name;
            members.Add((JsonNode?)new JsonObject
            {
                ["member"] = i + 1,
                ["name"] = c.Name,
                ["class"] = className,
                ["class_name"] = className,
                ["class_id"] = c.Class?.QualifiedId,
                ["skill_points"] = c.SkillPoints,
                ["skills"] = skillsArr,
                ["promotions"] = promosArr,
            });
        }

        return new JsonObject { ["members"] = members };
    }

    private sealed class SkillsListCommand : Command<int?>
    {
        public override string Verb => "skills";
        public override IReadOnlyList<string> Syntax => ["skills", "skills <member>"];
        public override string Description => "Shows each party member's spendable skill points, learned ranked skills (level & mastery tier), and class promotion history.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int? payload)
        {
            payload = null;
            if (words.Count == 0 || !words[0].Equals(Verb, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (words.Count == 1)
            {
                return true;
            }

            if (words.Count == 2 && int.TryParse(words[1], out int parsed))
            {
                payload = parsed;
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, int? only)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            for (int i = 0; i < campaign.Campaign.Party.Count; i++)
            {
                if (only is int target && i + 1 != target)
                {
                    continue;
                }

                Character c = campaign.Campaign.Party[i];
                List<string> parts = [];
                foreach ((string id, RankedSkill rs) in c.RankedSkills.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    Definition? def = FindSkill(campaign.Rules, id);
                    string tierName = TiersOf(campaign.Rules, def).FirstOrDefault(t => t.Rank == rs.Tier)?.Name ?? $"T{rs.Tier}";
                    parts.Add($"{def?.Name ?? id} Lv{rs.Level} ({tierName})");
                }

                string list = parts.Count > 0 ? string.Join(", ", parts) : "none";
                campaign.Emit(new TextFact($"[{i + 1}] {c.Name} ({c.ClassText}) — {c.SkillPoints} skill pts; skills: {list}."));
            }
        }
    }

    private sealed class SkillRaiseCommand : Command<(int Member, string Skill, int Ranks)>
    {
        public override string Verb => "skill";
        public override IReadOnlyList<string> Syntax => ["skill raise <member> <skill>", "skill raise <member> <skill> <ranks>"];
        public override string Description => "Spends skill points to raise a character's learned ranked skill.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string Skill, int Ranks) payload)
        {
            payload = default;
            if (words.Count is < 4 or > 5
                || !words[0].Equals(Verb, StringComparison.OrdinalIgnoreCase)
                || !words[1].Equals("raise", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(words[2], out int member))
            {
                return false;
            }

            int ranks = 1;
            if (words.Count == 5 && (!int.TryParse(words[4], out ranks) || ranks < 1))
            {
                return false;
            }

            payload = (member, words[3], ranks);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string Skill, int Ranks) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            RaiseSkill(campaign.Runner, payload.Member, payload.Skill, payload.Ranks, campaign.FactSink);
        }
    }

    private sealed class TeachCommand : Command<(int Member, string? Skill)>
    {
        public override string Verb => "teach";
        public override IReadOnlyList<string> Syntax => ["teach <member>", "teach <member> <skill>"];
        public override string Description => "Inside a skill_teacher event, learns a new skill or upgrades mastery tier for a party member.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string? Skill) payload)
        {
            payload = default;
            if (words.Count is < 2 or > 3
                || !words[0].Equals(Verb, StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(words[1], out int member))
            {
                return false;
            }

            payload = (member, words.Count == 3 ? words[2] : null);
            return true;
        }

        public override string? Refusal(DomainContext context, (int Member, string? Skill) payload) =>
            TeacherStateOf(context.State).Open is null ? "teach can only be used while speaking with a skill teacher." : null;

        public override void Run(DomainContext context, (int Member, string? Skill) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            Definition teacher = TeacherStateOf(campaign.State).Open!;
            List<TeacherOffer> offers = OffersOf(campaign.Rules, teacher);
            TeacherOffer? chosen;
            if (payload.Skill is null)
            {
                if (offers.Count != 1)
                {
                    campaign.Emit(new RefusedFact($"Name which skill to train: {string.Join(", ", offers.Select(o => o.Skill.Id))}."));
                    return;
                }

                chosen = offers[0];
            }
            else
            {
                string token = payload.Skill;
                List<TeacherOffer> matches = offers.Where(o =>
                    string.Equals(o.Skill.Id, token, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(o.Skill.QualifiedId, token, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(o.Skill.Name, token, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(o => o.Tier.Rank)
                    .ToList();
                int currentTier = payload.Member >= 1 && payload.Member <= campaign.Campaign.Party.Count && matches.Count > 0
                    && campaign.Campaign.Party[payload.Member - 1].RankedSkills.TryGetValue(matches[0].Skill.Id, out RankedSkill? rs)
                    ? rs.Tier
                    : 0;
                chosen = matches.FirstOrDefault(o => o.Tier.Rank > currentTier) ?? matches.LastOrDefault();
                if (chosen is null)
                {
                    campaign.Emit(new RefusedFact($"This teacher does not offer '{token}'. Offers: {string.Join(", ", offers.Select(o => o.Skill.Id))}."));
                    return;
                }
            }

            TeachSkill(campaign.Runner, payload.Member, chosen.Skill, chosen.Tier, chosen.Cost, chosen.Currency, teacher, chosen.GuardPath, campaign.FactSink);
        }
    }

    private sealed class PromoteCommand : Command<(int Member, string ClassToken)>
    {
        public override string Verb => "promote";
        public override IReadOnlyList<string> Syntax => ["promote <member> <class>"];
        public override string Description => "Promotes a party member along their class's branching promotion ladder.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string ClassToken) payload)
        {
            payload = default;
            if (words.Count != 3
                || !words[0].Equals(Verb, StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(words[1], out int member))
            {
                return false;
            }

            payload = (member, words[2]);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string ClassToken) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (campaign.Rules.Find(DefinitionTypes.Class, payload.ClassToken, out string? problem) is not Definition target)
            {
                campaign.Emit(new RefusedFact(problem ?? $"There is no class '{payload.ClassToken}'."));
                return;
            }

            PromoteClass(campaign.Runner, payload.Member, target, null, campaign.Dice, campaign.FactSink);
        }
    }
}
