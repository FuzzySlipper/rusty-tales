using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Spells outside a fight: <c>cast</c> and <c>memorise</c> over
/// <see cref="Spells"/>, preparing them again at a rest that says so, and the
/// spell_reward event kind over <see cref="SpellRewards"/>, with its check.
/// What a character knows and has prepared is saved with the character, and
/// casting in a turn fight is the fight's own.
/// </summary>
public sealed class SpellsDomain : ITalesDomain
{
        /// <summary>The spell_reward event kind.</summary>
    public static DefinitionType Reward { get; } = new(
        "spell_reward",
        "Awards one unknown spell to each named party member, or every member when member is omitted. The ruleset chooses the highest-level spell that member can cast; the final draw is uniform among that level's unknown spells.",
        [
            new("text", new TextKind(), false, "What the party sees before the individual reward facts."),
            new("member", new IntegerKind(), false, "Party member number; omit to award every active party member."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "scroll_reward", "kind": "spell_reward", "text": "The recovered scroll reveals a new lesson.", "member": 1, "next": "road" }""");

    public string Id => "spells";

    public string Description => "Casting outside a fight, memorising spells and spell reward events.";

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", Reward, RunReward));
        domain.Command(new CastCommand());
        domain.Command(new MemoriseCommand());
        domain.Fact("spell_reward", "A spell reward teaches a member a spell, or explains why it can't.");
        domain.Fact("memorised", "A member's daily list of memorised copies, prepared at the next rest that prepares spells.");
        domain.ReadCheck("spell", null, "spell.item-costs", CheckSpellItemCosts);
        domain.SetCheck("event.spell-reward", Check);
    }

    private static IDefinition? RunReward(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.SpellRewards.SpellReward((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static void CheckSpellItemCosts(IDefinition definition, Action<string, string> report)
    {
        if (!definition.Json.TryGetProperty("item_costs", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        for (int i = 0; i < list.GetArrayLength(); i++)
        {
            if (list[i].TryGetProperty("count", out JsonElement countEl) && countEl.GetInt32() < 1)
            {
                report($"$.item_costs[{i}].count", "A spell item_costs count must be at least 1.");
            }
        }
    }

    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Reward.Name))
        {
            if (definition.Json.TryGetProperty("member", out JsonElement member) && member.GetInt32() < 1)
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation("$.member");
                report(new ModuleDiagnostic("event.spell-reward", "A spell reward member number must be at least 1; omit it to reward every active party member.", module, file, jsonPath));
            }
        }
    }

    private sealed class CastCommand : Command<(int Member, string Spell, int? Target, string? TargetToken)>
    {
        private static readonly string[] Aims = ["at", "on"];

        public override string Verb => "cast";

        public override IReadOnlyList<string> Syntax => ["cast <member> <spell>", "cast <member> <spell> <target>"];

        public override string Description => "The member casts a field spell, on the party, another member or a named target. cast <spell> at <target> casts it at something in the world instead.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string Spell, int? Target, string? TargetToken) payload)
        {
            payload = default;
            IReadOnlyList<Characters.Character> party = CampaignContext.Of(context).Campaign.Party;
            if (words.Skip(1).Any(word => Aims.Contains(word, StringComparer.OrdinalIgnoreCase))
                || words.Count < 3
                || !CampaignRunner.TryResolveMemberToken(party, words[1], out int member))
            {
                return false;
            }

            if (words.Count == 3)
            {
                payload = (member, words[2], null, null);
                return true;
            }

            string targetToken = words.Count == 4 ? words[3] : string.Join(' ', words.Skip(3));
            int? target = words.Count == 4 && CampaignRunner.TryResolveMemberToken(party, words[3], out int resolved) ? resolved : null;
            payload = (member, words[2], target, targetToken);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string Spell, int? Target, string? TargetToken) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Spells.Cast(payload.Member, payload.Spell, payload.Target, context.Dice, campaign.FactSink, payload.TargetToken);
        }
    }

    private sealed class MemoriseCommand : Command<(int Member, string[] Spells)>
    {
        public override string Verb => "memorise";

        public override IReadOnlyList<string> Syntax => ["memorise <member>", "memorise <member> <spell> [<spell> ...]"];

        public override string Description => "Sets the copies the member memorises each day, in order (a spell twice for two copies); with no spells, its known spells in order. They are prepared at the next rest that prepares spells.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string[] Spells) payload)
        {
            payload = default;
            if (words.Count < 2 || !CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int member))
            {
                return false;
            }

            payload = (member, [.. words.Skip(2)]);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string[] Spells) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Spells.Memorise(payload.Member, payload.Spells, campaign.FactSink);
        }
    }
}

/// <summary>A member's new daily list of memorised copies, prepared at the next rest that prepares spells.</summary>
public sealed record MemorisedFact(int Member, string Who, IReadOnlyList<Definition> Spells) : PlayFact
{
    public override string Kind => "memorised";

    public override string Describe() => Spells.Count == 0
        ? $"{Who} will memorise nothing at the next rest that prepares spells."
        : $"{Who} will memorise {string.Join(", ", Spells.Select(spell => spell.Name))} at the next rest that prepares spells.";
}
