using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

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

    /// <summary>Record shape returned by <c>pool_get</c> and <c>pools_of</c>.</summary>
    public static ScriptRecord ResourcePoolRecord { get; } = new(
        "ResourcePoolInfo",
        "One named per-character resource pool (current and maximum, e.g. a magic realm point pool).",
        [
            new("pool", Kernel.Expressions.ExprType.Text, "Pool identifier."),
            new("current", Kernel.Expressions.ExprType.Number, "Current pool value."),
            new("max", Kernel.Expressions.ExprType.Number, "Maximum pool value."),
        ]);

    public static DefinitionType CastSpellOp { get; } = new(
        "cast_spell",
        "Casts a spell through the shared out-of-combat spell pipeline with optional power level and context (field, character, treasure, or custom).",
        [
            new("member", new TextKind(), true, "The casting party member's character ID."),
            new("spell", new ReferenceKind("spell"), true, "Spell definition (module:id)."),
            new("target", new TextKind(), false, "Optional target: a party member's character ID, or the target the spell takes (an object, a direction, a cell)."),
            new("power", new IntegerKind(), false, "Optional effective cast power level (>= 1; defaults to spell.power.default or 1)."),
            new("context", new TextKind(), false, "Optional cast context name (default \"field\"; e.g. \"field\", \"character\", \"treasure\")."),
            new("ignore_known", new BooleanKind(), false, "If true, skips known-spell and level-gate checks (useful for device/scroll casting; default false)."),
            new("ignore_costs", new BooleanKind(), false, "If true, skips track, pool, preparation, and reagent deductions (default false)."),
        ],
        """{ "op": "cast_spell", "member": "aria.1", "spell": "rules:fireball", "power": 4, "context": "field" }""");

    public static DefinitionType MemoriseSpellsOp { get; } = new(
        "memorise_spells",
        "Sets a party member's daily memorised spell list (prepared on the next rest that prepares spells), respecting known spells, spell slots, and preparation rules. Pass an empty list to memorise known spells in order.",
        [
            new("member", new TextKind(), true, "The party member's character ID."),
            new("spells", new ListKind(new ReferenceKind("spell")), true, "Ordered spell IDs (module:id) to memorise, or [] to memorise known spells in order."),
        ],
        """{ "op": "memorise_spells", "member": "aria.1", "spells": ["rules:heal", "rules:light"] }""");

    /// <summary><c>inscribe_spell</c> as a script gives it: it names the member, where a list in data acts on its target.</summary>
    public static DefinitionType InscribeSpellOp { get; } = OperationTypes.InscribeSpell with
    {
        Fields =
        [
            .. OperationTypes.InscribeSpell.Fields.Where(field => field.Name is not ("to" or "member")),
            new("member", new TextKind(), false, "Whose spellbook: a party member's character ID, 1-based slot, or \"selected\" (default: the first member)."),
        ],
    };

    public static DefinitionType LearnSpellOp { get; } = new(
        "learn_spell",
        "Teaches a spell to a party member (adds it to their known spells list, persisting across saves).",
        [
            new("member", new TextKind(), true, "The party member's character ID, 1-based slot, \"selected\", \"random\", or \"first_eligible\"."),
            new("spell", new ReferenceKind("spell"), true, "Spell definition (module:id)."),
            new("bypass_checks", new BooleanKind(), false, "If true, bypasses class list/track checks so custom school/realm progression can teach any spell (default false)."),
        ],
        """{ "op": "learn_spell", "member": "selected", "spell": "rules:fireball", "bypass_checks": true }""");

    public static DefinitionType ForgetSpellOp { get; } = new(
        "forget_spell",
        "Removes a spell from a party member's known, memorised, and prepared spell lists.",
        [
            new("member", new TextKind(), true, "The party member's character ID."),
            new("spell", new ReferenceKind("spell"), true, "Spell definition (module:id)."),
        ],
        """{ "op": "forget_spell", "member": "aria.1", "spell": "rules:fireball" }""");

    public static DefinitionType SetPoolOp { get; } = new(
        "set_pool",
        "Creates, sets, or adjusts a named per-character resource pool (current and/or max), persisting across saves and combat.",
        [
            new("member", new TextKind(), true, "The party member's character ID."),
            new("pool", new TextKind(), true, "Named resource pool ID (for example \"fire\", \"water\", \"mental\")."),
            new("current", new NumberKind(), false, "Absolute current pool value."),
            new("max", new NumberKind(), false, "Absolute maximum pool value."),
            new("delta_current", new NumberKind(), false, "Signed delta added to current pool value."),
            new("delta_max", new NumberKind(), false, "Signed delta added to maximum pool value."),
            new("clamp", new BooleanKind(), false, "If true (default), clamps current to [0, max] after updates."),
        ],
        """{ "op": "set_pool", "member": "aria.1", "pool": "fire", "delta_max": 4, "delta_current": 4 }""");

    public static DefinitionType RestorePoolsOp { get; } = new(
        "restore_pools",
        "Restores one or all named resource pools toward their maximum for one party member or the whole party.",
        [
            new("member", new TextKind(), false, "Optional character ID of a party member; omit for all party members."),
            new("pool", new TextKind(), false, "Optional specific pool ID; omit to restore every pool on each targeted member."),
            new("fraction", new NumberKind(), false, "Fraction of max to restore (0..1; default 1.0 restores to full max)."),
        ],
        """{ "op": "restore_pools", "member": "aria.1" }""");

    public string Id => "spells";

    public string Description => "Casting outside a fight, memorising spells and spell reward events.";

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", Reward, RunReward));
        domain.Command(new CastCommand());
        domain.Command(new SpellsListCommand());
        domain.Command(new MemoriseCommand());
        domain.Fact("spell_reward", "A spell reward teaches a member a spell, or explains why it can't.");
        domain.Fact("memorised", "A member's daily list of memorised copies, prepared at the next rest that prepares spells.");
        domain.ReadCheck("spell", null, "spell.item-costs", CheckSpellItemCosts);
        domain.ReadCheck("spell", null, "spell.min-level", CheckSpellMinLevel);
        domain.ReadCheck("item", null, "item.spellbook", CheckItemSpellbook);
        domain.SetCheck("event.spell-reward", Check);
        domain.ScriptOperation(new ScriptOperation(InscribeSpellOp, ApplyInscribeSpellScript));
        domain.ScriptOperation(new ScriptOperation(CastSpellOp, ApplyCastSpellScript));
        domain.ScriptOperation(new ScriptOperation(MemoriseSpellsOp, ApplyMemoriseSpellsScript));
        domain.ScriptOperation(new ScriptOperation(LearnSpellOp, ApplyLearnSpellScript));
        domain.ScriptOperation(new ScriptOperation(ForgetSpellOp, ApplyForgetSpellScript));
        domain.ScriptOperation(new ScriptOperation(SetPoolOp, ApplySetPoolScript));
        domain.ScriptOperation(new ScriptOperation(RestorePoolsOp, ApplyRestorePoolsScript));
        domain.ScriptQuery(new ScriptQuery(
            "pool_get",
            "Returns one named resource pool ({ pool, current, max }) on a party member (by character ID), or null if absent.",
            [("member", Kernel.Expressions.ExprType.Text), ("pool", Kernel.Expressions.ExprType.Text)],
            ScriptField.RecordOf("pool", ResourcePoolRecord, "The named resource pool, or null if absent.", nullable: true),
            QueryPoolGet));
        domain.ScriptQuery(new ScriptQuery(
            "pools_of",
            "Returns every named resource pool on a party member (by character ID) in deterministic ordinal order.",
            [("member", Kernel.Expressions.ExprType.Text)],
            ScriptField.RecordOf("pools", ResourcePoolRecord, "All named resource pools on the member.", list: true),
            QueryPoolsOf));
    }

    private static void ApplyCastSpellScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ScriptMembers.Require(campaign, json, "cast_spell");
        if (!json.TryGetProperty("spell", out JsonElement spellEl) || spellEl.ValueKind != JsonValueKind.String)
        {
            throw new ScriptValueException("cast_spell needs spell, as text");
        }

        string spellId = spellEl.GetString()!;
        string? targetToken = json.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tEl.GetString())
            ? tEl.GetString()!.Trim()
            : null;
        int? targetMember = ScriptMembers.Find(campaign.Campaign.Party, targetToken) is Character targeted
            ? campaign.Campaign.Party.IndexOf(targeted) + 1
            : null;
        int? power = json.TryGetProperty("power", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Number
            ? pEl.GetInt32()
            : null;
        string castContext = json.TryGetProperty("context", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cEl.GetString())
            ? cEl.GetString()!
            : "field";
        bool ignoreKnown = json.TryGetProperty("ignore_known", out JsonElement ikEl) && ikEl.ValueKind == JsonValueKind.True;
        bool ignoreCosts = json.TryGetProperty("ignore_costs", out JsonElement icEl) && icEl.ValueKind == JsonValueKind.True;

        // When a turn-based combat is active (or context is explicitly "combat"), route through the combat command owner (R12003-1).
        if (campaign.Campaign.PendingCombat is not null || string.Equals(castContext, "combat", StringComparison.OrdinalIgnoreCase))
        {
            if (campaign.Campaign.PendingCombat is null)
            {
                throw new ScriptRefusedException("cast_spell in combat context requires an active turn-based combat.");
            }

            Definition? resolvedSpell = campaign.Rules.Find(DefinitionTypes.Spell, spellId, out string? spellProblem);
            if (resolvedSpell is null)
            {
                throw new ScriptValueException(spellProblem ?? $"cast_spell names unknown spell \"{spellId}\"");
            }

            Combat.CombatObservation? obs = campaign.Runner.Fights.ObserveCombat(RustyTales.Kernel.Random.DeterministicRandom.Shared);
            if (obs?.PendingDecision is null)
            {
                throw new ScriptRefusedException("Combat is not currently awaiting a live action decision.");
            }

            Character requestedMember = campaign.Campaign.Party[member - 1];
            Combat.Combatant? activeCombatant = campaign.Runner.Fights.ActiveCombatRunner?.CombatantById(obs.PendingDecision.ActorId);
            if (activeCombatant is null || !ReferenceEquals(activeCombatant.Character, requestedMember))
            {
                throw new ScriptRefusedException($"It is not {requestedMember.Name}'s turn in combat.");
            }

            Combat.CombatActionChoice? choice = obs.PendingDecision.Actions.FirstOrDefault(a =>
                string.Equals(a.SpellId, resolvedSpell.QualifiedId, StringComparison.OrdinalIgnoreCase));
            if (choice is null)
            {
                throw new ScriptRefusedException($"{resolvedSpell.Name} is not an available combat action for the active actor.");
            }

            List<string> targetIds = [];
            if (targetToken is not null)
            {
                targetIds.Add(campaign.Runner.Fights.ActiveCombatRunner?.CombatantById(targetToken)?.Id ?? targetToken);
            }
            else if (choice.Targets.Count == 1)
            {
                targetIds.Add(choice.Targets[0].Id);
            }
            else if (choice.TargetMode is "all" or "group")
            {
                targetIds.AddRange(choice.Targets.Select(t => t.Id));
            }

            Campaigns.CampaignCombatCommandResult combatResult = campaign.Runner.Fights.SubmitCombat(
                new Combat.CombatCommand.UseAction(obs.PendingDecision.ActorId, choice.Id, targetIds, null, Power: power),
                RustyTales.Kernel.Random.DeterministicRandom.Shared);
            if (!combatResult.Accepted)
            {
                throw new ScriptRefusedException(combatResult.Reason ?? $"Combat cast of {resolvedSpell.Name} was refused.");
            }

            campaign.FactSink.AddRange(combatResult.Facts);
            return;
        }

        List<PlayFact> local = [];
        bool ok = campaign.Runner.Spells.Cast(member, spellId, targetMember, campaign.Dice, local, targetToken, power, castContext, ignoreKnown, ignoreCosts);
        if (!ok)
        {
            throw new ScriptRefusedException(local.OfType<RefusedFact>().FirstOrDefault()?.Reason ?? $"Could not cast {spellId}.");
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyMemoriseSpellsScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ScriptMembers.Require(campaign, json, "memorise_spells");
        if (!json.TryGetProperty("spells", out JsonElement spellsEl) || spellsEl.ValueKind != JsonValueKind.Array)
        {
            throw new ScriptValueException("memorise_spells needs spells, as a list of spell IDs");
        }

        List<string> spellIds = [];
        foreach (JsonElement entry in spellsEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(entry.GetString()))
            {
                throw new ScriptValueException("memorise_spells spells entries must be non-empty spell ID strings");
            }

            spellIds.Add(entry.GetString()!.Trim());
        }

        List<PlayFact> local = [];
        campaign.Runner.Spells.Memorise(member, spellIds, local);
        if (local.OfType<RefusedFact>().FirstOrDefault() is RefusedFact refused)
        {
            throw new ScriptRefusedException(refused.Reason);
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyLearnSpellScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!json.TryGetProperty("spell", out JsonElement spellEl) || spellEl.ValueKind != JsonValueKind.String)
        {
            throw new ScriptValueException("learn_spell needs spell, as text");
        }

        string spellId = spellEl.GetString()!;
        Definition spell = campaign.Rules.Find(DefinitionTypes.Spell, spellId, out string? problem)
            ?? throw new ScriptValueException(problem ?? $"learn_spell names unknown spell \"{spellId}\"");
        bool bypass = json.TryGetProperty("bypass_checks", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.True;
        Character character = ResolveLearnSpellMember(campaign, json, spell, bypass);
        string? problemToLearn = SpellAccess.LearnProblem(campaign.Rules, character, spell);
        if (!bypass && problemToLearn is string refusal)
        {
            throw new ScriptRefusedException($"{character.Name} cannot learn {spell.Name}: {refusal}");
        }

        if (bypass && CharacterRules.SpellProblem(campaign.Rules, character, spell) is not null)
        {
            character.RetainedSpells = true;
        }

        if (!character.Spells.Contains(spell))
        {
            character.Spells.Add(spell);
        }
    }

    private static Character ResolveLearnSpellMember(CampaignContext campaign, JsonElement json, Definition spell, bool bypass)
    {
        if (json.TryGetProperty("member", out JsonElement memberEl) && memberEl.ValueKind == JsonValueKind.String)
        {
            string token = memberEl.GetString()!.Trim();
            IReadOnlyList<Character> party = campaign.Campaign.Party;
            if (string.Equals(token, "selected", StringComparison.OrdinalIgnoreCase))
            {
                if (party.Count == 0)
                {
                    throw new ScriptRefusedException("learn_spell cannot target selected member: the party is empty.");
                }

                int selected = Math.Clamp(campaign.Campaign.SelectedMember ?? 1, 1, party.Count);
                return party[selected - 1];
            }

            if (string.Equals(token, "random", StringComparison.OrdinalIgnoreCase))
            {
                if (party.Count == 0)
                {
                    throw new ScriptRefusedException("learn_spell cannot target random member: the party is empty.");
                }

                List<Character> pool = bypass
                    ? [.. party]
                    : party.Where(c => SpellAccess.LearnProblem(campaign.Rules, c, spell) is null).ToList();
                if (pool.Count == 0)
                {
                    pool.AddRange(party);
                }

                return pool[(int)campaign.Dice.Roll(1, pool.Count) - 1];
            }

            if (string.Equals(token, "first_eligible", StringComparison.OrdinalIgnoreCase))
            {
                if (party.Count == 0)
                {
                    throw new ScriptRefusedException("learn_spell cannot target first_eligible member: the party is empty.");
                }

                Character? match = bypass
                    ? party[0]
                    : party.FirstOrDefault(c => SpellAccess.LearnProblem(campaign.Rules, c, spell) is null);
                return match ?? party[0];
            }

            if (int.TryParse(token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int slot)
                && slot >= 1 && slot <= party.Count)
            {
                return party[slot - 1];
            }
        }

        int member = ScriptMembers.Require(campaign, json, "learn_spell");
        return campaign.Campaign.Party[member - 1];
    }

    private static void ApplyForgetSpellScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ScriptMembers.Require(campaign, json, "forget_spell");
        if (!json.TryGetProperty("spell", out JsonElement spellEl) || spellEl.ValueKind != JsonValueKind.String)
        {
            throw new ScriptValueException("forget_spell needs spell, as text");
        }

        string spellId = spellEl.GetString()!;
        Definition spell = campaign.Rules.Find(DefinitionTypes.Spell, spellId, out string? problem)
            ?? throw new ScriptValueException(problem ?? $"forget_spell names unknown spell \"{spellId}\"");
        Character character = campaign.Campaign.Party[member - 1];
        character.Spells.Remove(spell);
        character.Memorised.RemoveAll(s => s == spell);
        character.Prepared?.RemoveAll(s => s == spell);
    }

    private static IDictionary<string, Combat.ResourcePoolValue> PoolsFor(CampaignContext campaign, Character character)
    {
        if (campaign.Runner.Fights.ActiveCombatRunner?.CombatantById(character.Id) is Combat.Combatant liveCombatant)
        {
            return liveCombatant.Creature.Pools;
        }

        return character.Pools;
    }

    private static void ApplySetPoolScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ScriptMembers.Require(campaign, json, "set_pool");
        if (!json.TryGetProperty("pool", out JsonElement poolEl) || poolEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(poolEl.GetString()))
        {
            throw new ScriptValueException("set_pool needs a non-empty pool ID");
        }

        string poolId = poolEl.GetString()!.Trim();
        Character character = campaign.Campaign.Party[member - 1];
        IDictionary<string, Combat.ResourcePoolValue> pools = PoolsFor(campaign, character);
        if (!pools.TryGetValue(poolId, out Combat.ResourcePoolValue? pool))
        {
            pool = new Combat.ResourcePoolValue();
            pools[poolId] = pool;
        }

        if (json.TryGetProperty("max", out JsonElement maxEl) && maxEl.ValueKind == JsonValueKind.Number)
        {
            pool.Max = Math.Max(0m, maxEl.GetDecimal());
        }

        if (json.TryGetProperty("delta_max", out JsonElement dmEl) && dmEl.ValueKind == JsonValueKind.Number)
        {
            pool.Max = Math.Max(0m, pool.Max + dmEl.GetDecimal());
        }

        if (json.TryGetProperty("current", out JsonElement curEl) && curEl.ValueKind == JsonValueKind.Number)
        {
            pool.Current = curEl.GetDecimal();
        }

        if (json.TryGetProperty("delta_current", out JsonElement dcEl) && dcEl.ValueKind == JsonValueKind.Number)
        {
            pool.Current += dcEl.GetDecimal();
        }

        bool clamp = !json.TryGetProperty("clamp", out JsonElement clEl) || clEl.ValueKind != JsonValueKind.False;
        if (clamp)
        {
            pool.Current = Math.Clamp(pool.Current, 0m, pool.Max);
        }
    }

    private static void ApplyRestorePoolsScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        List<Character> targets;
        if (json.TryGetProperty("member", out JsonElement mEl) && mEl.ValueKind != JsonValueKind.Null && (mEl.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(mEl.GetString())))
        {
            int member = ScriptMembers.Require(campaign, json, "restore_pools");
            targets = [campaign.Campaign.Party[member - 1]];
        }
        else
        {
            targets = [.. campaign.Campaign.Party];
        }

        string? poolFilter = json.TryGetProperty("pool", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pEl.GetString())
            ? pEl.GetString()!.Trim()
            : null;
        decimal fraction = json.TryGetProperty("fraction", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.Number
            ? Math.Clamp(fEl.GetDecimal(), 0m, 1m)
            : 1m;

        foreach (Character character in targets)
        {
            IDictionary<string, Combat.ResourcePoolValue> pools = PoolsFor(campaign, character);
            foreach ((string id, Combat.ResourcePoolValue pool) in pools)
            {
                if (poolFilter is not null && !string.Equals(id, poolFilter, StringComparison.Ordinal))
                {
                    continue;
                }

                if (fraction >= 1m)
                {
                    pool.Current = pool.Max;
                }
                else
                {
                    decimal add = decimal.Floor(pool.Max * fraction);
                    pool.Current = Math.Min(pool.Max, pool.Current + add);
                }
            }
        }
    }

    private static ScriptArg QueryPoolGet(DomainContext context, IReadOnlyList<Kernel.Expressions.Value> args)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (ScriptMembers.Find(campaign.Campaign.Party, args[0].Text) is not Character character)
        {
            return ScriptArg.Null;
        }

        string poolId = args[1].Text;
        IDictionary<string, Combat.ResourcePoolValue> pools = PoolsFor(campaign, character);
        if (!pools.TryGetValue(poolId, out Combat.ResourcePoolValue? pool))
        {
            return ScriptArg.Null;
        }

        return ScriptArg.Record(
            ("pool", ScriptArg.Of(poolId)),
            ("current", ScriptArg.Of(pool.Current)),
            ("max", ScriptArg.Of(pool.Max)));
    }

    private static ScriptArg QueryPoolsOf(DomainContext context, IReadOnlyList<Kernel.Expressions.Value> args)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (ScriptMembers.Find(campaign.Campaign.Party, args[0].Text) is not Character character)
        {
            return ScriptArg.Records([]);
        }

        IDictionary<string, Combat.ResourcePoolValue> pools = PoolsFor(campaign, character);
        return ScriptArg.Records(pools.Select(kv => (IReadOnlyList<(string, ScriptArg)>)[
            ("pool", ScriptArg.Of(kv.Key)),
            ("current", ScriptArg.Of(kv.Value.Current)),
            ("max", ScriptArg.Of(kv.Value.Max)),
        ]));
    }

    private static void ApplyInscribeSpellScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!json.TryGetProperty("spell", out JsonElement spellEl) || spellEl.ValueKind != JsonValueKind.String)
        {
            throw new ScriptValueException("inscribe_spell needs spell, as text");
        }

        string spellId = spellEl.GetString()!;
        Definition spell = campaign.Rules.Find(DefinitionTypes.Spell, spellId, out string? problem)
            ?? throw new ScriptValueException(problem ?? $"inscribe_spell names unknown spell '{spellId}'.");

        Definition? bookItem = null;
        if (json.TryGetProperty("item", out JsonElement itemEl) && itemEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(itemEl.GetString()))
        {
            string itemId = itemEl.GetString()!;
            bookItem = campaign.Rules.Find(DefinitionTypes.Item, itemId, out string? itemProblem)
                ?? throw new ScriptValueException(itemProblem ?? $"inscribe_spell names unknown item '{itemId}'.");
        }

        Character? recipient = json.TryGetProperty("member", out _)
            ? campaign.Campaign.Party[ScriptMembers.Require(campaign, json, "inscribe_spell") - 1]
            : campaign.Campaign.Party.FirstOrDefault();
        SharedOperation.Refused(SpellAccess.Inscribe(campaign.Rules, campaign.Campaign, recipient, bookItem, spell, campaign.FactSink));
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

    private static void CheckSpellMinLevel(IDefinition definition, Action<string, string> report)
    {
        if (definition.Json.TryGetProperty("min_level", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Number && minEl.GetInt32() < 1)
        {
            report("$.min_level", "A spell min_level must be at least 1.");
        }
    }

    private static void CheckItemSpellbook(IDefinition definition, Action<string, string> report)
    {
        bool isSpellbook = definition.Json.TryGetProperty("spellbook", out JsonElement sbEl) && sbEl.ValueKind == JsonValueKind.True;
        if (definition.Json.TryGetProperty("spells", out JsonElement spellsEl) && spellsEl.ValueKind == JsonValueKind.Array && spellsEl.GetArrayLength() > 0 && !isSpellbook)
        {
            report("$.spells", "An item with \"spells\" must also set \"spellbook\": true.");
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

    private sealed class CastCommand : Command<(int Member, string Spell, int? Target, string? TargetToken, int? Power, string Context)>
    {
        private static readonly string[] Aims = ["at", "on"];

        public override string Verb => "cast";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["cast <member> <spell>", "cast <member> <spell> [at|on] <target>", "cast <member> <spell> [at|on <target>] [--power <n>] [--context <ctx>]"];

        public override string Description => "The member casts a spell by id or name (optionally at --power <n> or --context <ctx>), on the party, another member or a named target. cast <spell> at <target> casts it at something in the world instead.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string Spell, int? Target, string? TargetToken, int? Power, string Context) payload)
        {
            payload = default;
            CampaignContext campaign = CampaignContext.Of(context);
            IReadOnlyList<Characters.Character> party = campaign.Campaign.Party;
            if (words.Count < 3 || !CampaignRunner.TryResolveMemberToken(party, words[1], out int member))
            {
                return false;
            }

            int? power = null;
            string castContext = "field";
            List<string> positional = [];
            for (int index = 2; index < words.Count; index++)
            {
                string word = words[index];
                if (word.Equals("--power", StringComparison.OrdinalIgnoreCase) || word.Equals("-p", StringComparison.OrdinalIgnoreCase))
                {
                    if (index + 1 >= words.Count || !int.TryParse(words[index + 1], out int parsedPower))
                    {
                        return false;
                    }

                    power = parsedPower;
                    index++;
                }
                else if (word.Equals("--context", StringComparison.OrdinalIgnoreCase))
                {
                    if (index + 1 >= words.Count || string.IsNullOrWhiteSpace(words[index + 1]))
                    {
                        return false;
                    }

                    castContext = words[index + 1];
                    index++;
                }
                else
                {
                    positional.Add(word);
                }
            }

            if (positional.Count == 0)
            {
                return false;
            }

            // Support `cast <member> <spell name> at|on <party-member>` alongside world-targeted aimed casts.
            bool hasAimWord = positional.Any(word => Aims.Contains(word, StringComparer.OrdinalIgnoreCase));
            if (hasAimWord)
            {
                for (int prepIdx = positional.Count - 2; prepIdx >= 1; prepIdx--)
                {
                    if (!Aims.Contains(positional[prepIdx], StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string after = string.Join(' ', positional.Skip(prepIdx + 1));
                    if (CampaignRunner.TryResolveMemberToken(party, after, out int aimTarget))
                    {
                        string before = string.Join(' ', positional.Take(prepIdx));
                        payload = (member, before, aimTarget, after, power, castContext);
                        return true;
                    }
                }

                return false;
            }

            Characters.Character? caster = member >= 1 && member <= party.Count ? party[member - 1] : null;
            for (int count = positional.Count; count >= 1; count--)
            {
                string candidate = string.Join(' ', positional.Take(count));
                if (Spells.TryFindSpellByNameOrId(campaign.Rules, campaign.Campaign, caster, candidate, out string? ambiguity) is not null
                    || ambiguity is not null)
                {
                    if (count == positional.Count)
                    {
                        payload = (member, candidate, null, null, power, castContext);
                        return true;
                    }

                    string targetToken = string.Join(' ', positional.Skip(count));
                    int? target = CampaignRunner.TryResolveMemberToken(party, targetToken, out int resolved) ? resolved : null;
                    payload = (member, candidate, target, targetToken, power, castContext);
                    return true;
                }
            }

            if (positional.Count == 1)
            {
                payload = (member, positional[0], null, null, power, castContext);
                return true;
            }

            if (CampaignRunner.TryResolveMemberToken(party, positional[^1], out int trailingTarget))
            {
                string spellPhrase = string.Join(' ', positional.Take(positional.Count - 1));
                payload = (member, spellPhrase, trailingTarget, positional[^1], power, castContext);
                return true;
            }

            payload = (member, string.Join(' ', positional), null, null, power, castContext);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string Spell, int? Target, string? TargetToken, int? Power, string Context) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Spells.Cast(payload.Member, payload.Spell, payload.Target, context.Dice, campaign.FactSink, payload.TargetToken, payload.Power, payload.Context);
        }
    }

    private sealed class SpellsListCommand : Command<int?>
    {
        public override string Verb => "spells";
        public override IReadOnlyList<string> Syntax => ["spells", "spells <member>"];
        public override string Description => "Lists each party member's known spells with their costs (and memorised copies, when the class prepares spells).";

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

            CampaignContext campaign = CampaignContext.Of(context);
            if (words.Count == 2 && CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, words[1], out int parsed))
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
                List<string> known = [];
                foreach (Definition spell in SpellAccess.EffectiveSpells(campaign.Rules, campaign.Campaign, c).OrderBy(spell => spell.Name, StringComparer.Ordinal))
                {
                    string cost = "";
                    if (spell.Json.TryGetProperty("cost", out JsonElement costEl) && costEl.ValueKind == JsonValueKind.Object)
                    {
                        cost = string.Join(", ", costEl.EnumerateObject()
                            .Select(p => $"{p.Name} {p.Value.GetRawText().Trim('"')}"));
                    }
                    known.Add(cost.Length > 0 ? $"{spell.Name} ({cost})" : spell.Name);
                }

                string knownText = known.Count > 0 ? string.Join(", ", known) : "none";
                List<string> prepared = c.Memorised.Select(spell => spell.Name).ToList();
                string preparedText = prepared.Count > 0 ? $"; memorised: {string.Join(", ", prepared)}" : "";
                campaign.Emit(new TextFact($"[{i + 1}] {c.Name} ({c.ClassText}) — spells: {knownText}{preparedText}."));
            }
        }
    }

    private sealed class MemoriseCommand : Command<(int Member, string[] Spells)>
    {
        public override string Verb => "memorise";

        public override IReadOnlyList<string> Syntax => ["memorise", "memorise <member>", "memorise <member> <spell> [<spell> ...]"];

        public override string Description => "Sets the copies the member memorises each day, in order (a spell twice for two copies); with no spells, its known spells in order. They are prepared at the next rest that prepares spells.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string[] Spells) payload)
        {
            payload = default;
            if (words.Count == 1)
            {
                payload = (0, []);
                return true;
            }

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
            if (payload.Member == 0)
            {
                for (int i = 0; i < campaign.Campaign.Party.Count; i++)
                {
                    Character c = campaign.Campaign.Party[i];
                    List<string> known = c.Spells.OrderBy(spell => spell.Name, StringComparer.Ordinal).Select(spell => spell.Name).ToList();
                    List<string> plan = CharacterRules.MemorisedPlan(campaign.Rules, c).Select(spell => spell.Name).ToList();
                    campaign.Emit(new TextFact($"[{i + 1}] {c.Name} ({c.ClassText}) — known: {(known.Count > 0 ? string.Join(", ", known) : "none")}; memorised: {(plan.Count > 0 ? string.Join(", ", plan) : "none")}."));
                }
                return;
            }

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
