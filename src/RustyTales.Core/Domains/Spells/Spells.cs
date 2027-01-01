using RustyTales.Kernel.Modules;
using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>One out-of-combat spell a character knows, its target mode, optional variable power bounds, and whether it can be cast right now.</summary>
public sealed record FieldSpellOffer(
    Definition Spell,
    string Target,
    bool CanCast,
    string? Reason,
    int PowerMin = 1,
    int PowerMax = 1,
    int PowerDefault = 1);

/// <summary>Casting outside a fight: which field spells a member can cast, and casting one on the party, a member or a target.</summary>
public sealed class Spells(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Lists out-of-combat field spells known by a character (including carried spellbooks), with current castability and refusal reason.</summary>
    public IReadOnlyList<FieldSpellOffer> FieldSpellsOf(Character character)
    {
        List<FieldSpellOffer> offers = [];
        foreach (Definition spell in SpellAccess.EffectiveSpells(Rules, State, character))
        {
            if (CharacterRules.IsInertSpell(spell))
            {
                continue;
            }

            bool hasField = spell.Json.TryGetProperty("field", out JsonElement field);
            if (!hasField && !SpellPower.SupportsContext(spell, "field"))
            {
                continue;
            }

            string target = hasField ? field.GetProperty("target").GetString()! : "none";
            string? reason = FieldSpellProblem(character, spell);
            SpellPowerBounds bounds = SpellPower.ResolveBounds(Rules, character.ToCreature(), spell, null);
            offers.Add(new FieldSpellOffer(spell, target, reason is null, reason, bounds.Min, bounds.Max, bounds.Default));
        }

        return offers;
    }

    internal string? FieldSpellProblem(Character character, Definition spell)
    {
        if (CharacterRules.IsInertSpell(spell))
        {
            return $"{spell.Name} is inert and cannot be cast.";
        }

        if (runner.Grid.IsAntiMagicAtParty())
        {
            return "Magic fails here: this place is an anti-magic zone.";
        }

        if (SpellAccess.LevelProblem(Rules, character, spell) is string levelProblem)
        {
            return levelProblem;
        }

        if (CharacterRules.NeedsPreparing(Rules, character, spell)
            && !CharacterRules.PreparedLeft(Rules, character).Contains(spell))
        {
            return $"{character.Name} has no prepared copy of {spell.Name} left.";
        }

        if (!SpellItemCosts.CanPay(Rules, State, character, spell, out string? itemReason))
        {
            return itemReason;
        }

        Creature creature = character.ToCreature();
        SpellPowerBounds bounds = SpellPower.ResolveBounds(Rules, creature, spell, null);
        // For variable-power spells, check affordability at minimum power so selecting a lower
        // payable power in the spellbook stays castable even when default power exceeds balance (R12003-12).
        int checkPower = bounds.Variable ? bounds.Min : bounds.Default;
        Dictionary<string, decimal> poolCosts = SpellPower.EvaluatePoolCosts(Rules, creature, spell, checkPower, bounds.Max, null);
        if (!SpellPower.CanPayPools(creature, character.Name, spell, poolCosts, out string? poolReason))
        {
            return poolReason;
        }

        if (!spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            return null;
        }

        Evaluator evaluator = new(Rules, null);
        foreach (JsonProperty entry in cost.EnumerateObject())
        {
            Definition track = Rules.Reference(spell, $"$.cost.{entry.Name}");
            CompiledExpression expression = Rules.Expression(spell, $"$.cost.{entry.Name}");
            if (RuleSetBuilder.ContainsDice(expression.Root))
            {
                continue;
            }

            decimal price = Math.Max(0, evaluator.Evaluate(expression, new Scope(creature, null, SpellPower: checkPower, SpellMaxPower: bounds.Max, Spell: spell)).Number);
            decimal left = evaluator.TrackCurrent(creature, track);
            if (left < price)
            {
                return $"{character.Name} lacks enough {track.Name.ToLowerInvariant()} ({left} left, needs {price}).";
            }
        }

        return null;
    }

    /// <summary>
    /// Validates and spends a spell's access, level, preparation, reagent, and track costs for a scene check or area-object interaction,
    /// recording <see cref="SpellCastFact"/> and skill practice on success or emitting <paramref name="onFailure"/> when unable to cast.
    /// </summary>
    internal bool TrySpendSpell(
        Character caster,
        int member,
        Definition spell,
        string? targetName,
        bool checkAntiMagic,
        Func<string, PlayFact> onFailure,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (checkAntiMagic && runner.Grid.IsAntiMagicAtParty())
        {
            facts.Add(onFailure($"{caster.Name} tries to cast {spell.Name}, but magic fails in this anti-magic zone."));
            return false;
        }

        if (!SpellAccess.HasSpell(Rules, State, caster, spell))
        {
            facts.Add(onFailure(SpellAccess.RulesetUsesSpellbooks(Rules)
                ? $"{caster.Name} does not have {spell.Name} in a spellbook."
                : $"{caster.Name} does not know {spell.Name}."));
            return false;
        }

        if (SpellAccess.LevelProblem(Rules, caster, spell) is string levelReason)
        {
            facts.Add(onFailure(levelReason));
            return false;
        }

        bool needsPreparing = CharacterRules.NeedsPreparing(Rules, caster, spell);
        List<Definition> preparedLeft = needsPreparing ? CharacterRules.PreparedLeft(Rules, caster) : [];
        if (needsPreparing && !preparedLeft.Contains(spell))
        {
            facts.Add(onFailure($"{caster.Name} has no prepared copy of {spell.Name} left."));
            return false;
        }

        if (!SpellItemCosts.CanPay(Rules, State, caster, spell, out string? itemReason))
        {
            facts.Add(onFailure(itemReason!));
            return false;
        }

        Creature casterCreature = caster.ToLiveCreature();
        Evaluator evaluator = new(Rules, dice);
        List<(Definition Track, decimal Amount)> prices = [];
        if (spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            foreach (JsonProperty entry in cost.EnumerateObject())
            {
                Definition track = Rules.Reference(spell, $"$.cost.{entry.Name}");
                decimal amount = CampaignRunner.Located(spell, $"$.cost.{entry.Name}", () => Math.Max(0, evaluator.Evaluate(
                    Rules.Expression(spell, $"$.cost.{entry.Name}"), new Scope(casterCreature, null)).Number));
                decimal left = evaluator.TrackCurrent(casterCreature, track);
                if (left < amount)
                {
                    facts.Add(onFailure($"{caster.Name} lacks enough {track.Name.ToLowerInvariant()} to cast {spell.Name} ({left} left, needs {amount})."));
                    return false;
                }

                prices.Add((track, amount));
            }
        }

        List<(Definition Track, decimal Amount, decimal Left)> spent = [];
        foreach ((Definition track, decimal amount) in prices)
        {
            if (amount <= 0)
            {
                continue;
            }

            decimal current = evaluator.TrackCurrent(casterCreature, track);
            decimal next = current - amount;
            casterCreature.Track(track.Id).Current = next;
            spent.Add((track, amount, next));
        }

        if (needsPreparing)
        {
            preparedLeft.Remove(spell);
            caster.Prepared = preparedLeft;
        }

        SpellItemCosts.Spend(Rules, State, caster, spell);
        facts.Add(new SpellCastFact(member, caster.Name, spell, null, targetName, spent));
        runner.PartyStatus.RecordSpellSkillPractice(caster, spell, dice, facts);
        return true;
    }

    private static readonly string[] CastAimPrepositions = ["at", "on"];

    internal static string FormatSpellHint(Definition spell) => $"{spell.Name} ({spell.Id})";

    internal static bool IsWorldTargetSpell(Definition? spell) =>
        spell is not null
        && spell.Json.TryGetProperty("field", out JsonElement field)
        && field.TryGetProperty("target", out JsonElement targetEl)
        && targetEl.ValueKind == JsonValueKind.String
        && WorldSpellOperations.IsWorldTargetKind(targetEl.GetString()!);

    /// <summary>
    /// Splits the positional tokens of <c>cast &lt;member&gt; ...</c> (after flags are stripped) into
    /// <c>(Spell, Target, TargetToken)</c> for <see cref="SpellsDomain"/>, resolving the longest known spell
    /// prefix before interpreting <c>at</c>/<c>on</c> prepositions so spells like <c>LAY ON HANDS</c> work with
    /// bare, omitted, or prepositioned targets while preserving world-targeted and object casts.
    /// </summary>
    internal static bool TryParseCastPositional(
        RuleSet rules,
        CampaignState state,
        Character? caster,
        IReadOnlyList<string> positional,
        out string spell,
        out int? target,
        out string? targetToken)
    {
        spell = string.Empty;
        target = null;
        targetToken = null;
        if (positional.Count == 0)
        {
            return false;
        }

        IReadOnlyList<Character> party = state.Party;
        for (int count = positional.Count; count >= 1; count--)
        {
            string candidate = string.Join(' ', positional.Take(count));
            Definition? matched = TryFindSpellByNameOrId(rules, state, caster, candidate, out string? ambiguity);
            if (matched is null && ambiguity is null)
            {
                continue;
            }

            if (count == positional.Count)
            {
                spell = candidate;
                return true;
            }

            List<string> trailing = positional.Skip(count).ToList();
            if (trailing.Count >= 2 && CastAimPrepositions.Contains(trailing[0], StringComparer.OrdinalIgnoreCase))
            {
                if (IsWorldTargetSpell(matched))
                {
                    return false;
                }

                string afterPrep = string.Join(' ', trailing.Skip(1));
                if (CampaignRunner.TryResolveMemberToken(party, afterPrep, out int aimTarget))
                {
                    spell = candidate;
                    target = aimTarget;
                    targetToken = afterPrep;
                    return true;
                }

                return false;
            }

            spell = candidate;
            targetToken = string.Join(' ', trailing);
            target = CampaignRunner.TryResolveMemberToken(party, targetToken, out int resolved) ? resolved : null;
            return true;
        }

        bool hasAimWord = positional.Any(word => CastAimPrepositions.Contains(word, StringComparer.OrdinalIgnoreCase));
        if (hasAimWord)
        {
            for (int prepIdx = positional.Count - 2; prepIdx >= 1; prepIdx--)
            {
                if (!CastAimPrepositions.Contains(positional[prepIdx], StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                string after = string.Join(' ', positional.Skip(prepIdx + 1));
                if (CampaignRunner.TryResolveMemberToken(party, after, out int aimTarget))
                {
                    spell = string.Join(' ', positional.Take(prepIdx));
                    target = aimTarget;
                    targetToken = after;
                    return true;
                }
            }

            return false;
        }

        if (positional.Count == 1)
        {
            spell = positional[0];
            return true;
        }

        if (CampaignRunner.TryResolveMemberToken(party, positional[^1], out int trailingTarget))
        {
            spell = string.Join(' ', positional.Take(positional.Count - 1));
            target = trailingTarget;
            targetToken = positional[^1];
            return true;
        }

        spell = string.Join(' ', positional);
        return true;
    }

    internal static Definition? TryFindSpellByNameOrId(
        RuleSet rules,
        CampaignState state,
        Character? caster,
        string query,
        out string? ambiguityError)
    {
        ambiguityError = null;
        string trimmed = query.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (rules.Find(DefinitionTypes.Spell, trimmed, out string? findProblem) is Definition exact)
        {
            return exact;
        }

        if (findProblem is not null && findProblem.Contains("more than one module", StringComparison.Ordinal))
        {
            ambiguityError = findProblem;
            return null;
        }

        string normalized = NormalizeSpellName(trimmed);
        if (normalized.Length == 0)
        {
            return null;
        }

        if (caster is not null)
        {
            List<Definition> casterMatches = SpellAccess.EffectiveSpells(rules, state, caster)
                .Where(s => string.Equals(NormalizeSpellName(s.Name), normalized, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(s.Id, trimmed, StringComparison.OrdinalIgnoreCase))
                .GroupBy(s => s.QualifiedId, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();
            if (casterMatches.Count == 1)
            {
                return casterMatches[0];
            }

            if (casterMatches.Count > 1)
            {
                ambiguityError = $"'{trimmed}' matches multiple spells known by {caster.Name}: {string.Join(", ", casterMatches.Select(FormatSpellHint))}.";
                return null;
            }
        }

        List<Definition> allMatches = rules.OfType(DefinitionTypes.Spell)
            .Where(s => string.Equals(NormalizeSpellName(s.Name), normalized, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            .GroupBy(s => s.QualifiedId, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        if (allMatches.Count == 1)
        {
            return allMatches[0];
        }

        if (allMatches.Count > 1)
        {
            ambiguityError = $"'{trimmed}' matches multiple spells: {string.Join(", ", allMatches.Select(FormatSpellHint))}.";
            return null;
        }

        return null;
    }

    private static string NormalizeSpellName(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal bool Cast(
        int member,
        string spellId,
        int? targetMember,
        DiceRoller dice,
        List<PlayFact> facts,
        string? targetToken = null,
        int? requestedPower = null,
        string context = "field",
        bool ignoreKnown = false,
        bool ignoreCosts = false,
        Action? onAdmitted = null,
        SpellPowerBounds? powerBoundsOverride = null)
    {
        string normalizedContext = string.IsNullOrWhiteSpace(context) ? "field" : context.Trim().ToLowerInvariant();
        if (runner.Grid.IsAntiMagicAtParty())
        {
            facts.Add(new RefusedFact("magic fails here: this place is an anti-magic zone."));
            return false;
        }

        if (!runner.Equipment.TryPartyMember(member, "cast", out Character caster, facts))
        {
            return false;
        }

        if (TryFindSpellByNameOrId(Rules, State, caster, spellId, out string? ambiguityError) is not Definition spell)
        {
            if (ambiguityError is not null)
            {
                facts.Add(new RefusedFact(ambiguityError));
                return false;
            }

            IReadOnlyList<Definition> available = SpellAccess.EffectiveSpells(Rules, State, caster);
            string knownHint;
            if (available.Count > 0)
            {
                knownHint = $"{caster.Name}'s spells: {string.Join(", ", available.Select(FormatSpellHint))}.";
            }
            else
            {
                List<Definition> defined = Rules.OfType(DefinitionTypes.Spell).ToList();
                knownHint = defined.Count == 0
                    ? "No spells are defined."
                    : $"Known: {string.Join(", ", defined.Select(FormatSpellHint))}.";
            }

            facts.Add(new RefusedFact($"There is no spell '{spellId}'. {knownHint} Use cast <member> <spell> [target]."));
            return false;
        }

        if (CharacterRules.IsInertSpell(spell))
        {
            facts.Add(new RefusedFact($"{spell.Name} is inert and cannot be cast."));
            return false;
        }

        if (!ignoreKnown)
        {
            if (!SpellAccess.HasSpell(Rules, State, caster, spell))
            {
                IReadOnlyList<Definition> available = SpellAccess.EffectiveSpells(Rules, State, caster);
                if (SpellAccess.RulesetUsesSpellbooks(Rules))
                {
                    string carried = available.Count == 0
                        ? $"{caster.Name} carries no castable spells."
                        : $"{caster.Name}'s spells: {string.Join(", ", available.Select(FormatSpellHint))}.";
                    facts.Add(new RefusedFact($"{caster.Name} does not have {spell.Name} in a spellbook. {carried}"));
                }
                else
                {
                    string known = available.Count == 0
                        ? $"{caster.Name} knows no spells."
                        : $"{caster.Name}'s spells: {string.Join(", ", available.Select(FormatSpellHint))}.";
                    facts.Add(new RefusedFact($"{caster.Name} does not know {spell.Name}. {known}"));
                }

                return false;
            }

            if (SpellAccess.LevelProblem(Rules, caster, spell) is string levelReason)
            {
                facts.Add(new RefusedFact(levelReason));
                return false;
            }
        }

        bool hasField = spell.Json.TryGetProperty("field", out JsonElement field);
        bool contextAllowed = normalizedContext == "field"
            ? (hasField || SpellPower.SupportsContext(spell, "field"))
            : SpellPower.SupportsContext(spell, normalizedContext);
        if (!contextAllowed)
        {
            facts.Add(new RefusedFact(normalizedContext == "field"
                ? $"{spell.Name} can't be cast outside combat."
                : $"{spell.Name} can't be cast in context '{normalizedContext}'."));
            return false;
        }

        SpellPowerBounds powerBounds = powerBoundsOverride ?? SpellPower.ResolveBounds(Rules, caster.ToCreature(), spell, dice);
        if (!SpellPower.TryChoosePower(powerBounds, requestedPower, spell, out int chosenPower, out string? powerError))
        {
            facts.Add(new RefusedFact(powerError!));
            return false;
        }

        List<(Character Character, int Member)> recipients = [];
        int? recordedTargetMember = null;
        string? recordedTargetName = null;
        WorldSpellTarget? worldTarget = null;

        if (hasField && normalizedContext == "field")
        {
            string targetMode = field.GetProperty("target").GetString()!;
            switch (targetMode)
            {
                case "ally":
                {
                    if (targetMember is not int chosen)
                    {
                        facts.Add(new RefusedFact($"{spell.Name} needs a target party member: cast {member} {spell.Id} <target>."));
                        return false;
                    }

                    if (!runner.Equipment.TryPartyMember(chosen, "cast", out Character recipient, facts))
                    {
                        return false;
                    }

                    recipients.Add((recipient, chosen));
                    recordedTargetMember = chosen;
                    recordedTargetName = recipient.Name;
                    break;
                }
                case "self":
                {
                    if (targetMember is int chosen && chosen != member)
                    {
                        facts.Add(new RefusedFact($"{spell.Name} can only be cast on the caster ({caster.Name})."));
                        return false;
                    }

                    recipients.Add((caster, member));
                    recordedTargetMember = member;
                    recordedTargetName = caster.Name;
                    break;
                }
                case "party":
                {
                    if (targetMember is not null)
                    {
                        facts.Add(new RefusedFact($"{spell.Name} affects the whole party and takes no target member: cast {member} {spell.Id}."));
                        return false;
                    }

                    recipients.AddRange(State.Party.Select((partyMember, index) => (partyMember, index + 1)));
                    recordedTargetName = "the party";
                    break;
                }
                case "none":
                {
                    if (targetMember is not null)
                    {
                        facts.Add(new RefusedFact($"{spell.Name} takes no target member: cast {member} {spell.Id}."));
                        return false;
                    }

                    break;
                }
                case "direction":
                {
                    string raw = string.IsNullOrWhiteSpace(targetToken) ? "facing" : targetToken.Trim();
                    string[] parts = raw.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    string dirWord = parts[0].ToLowerInvariant();
                    string? extraArg = parts.Length > 1 ? parts[1] : null;
                    Facing? resolvedDir = dirWord switch
                    {
                        "n" or "north" => Facing.North,
                        "e" or "east" => Facing.East,
                        "s" or "south" => Facing.South,
                        "w" or "west" => Facing.West,
                        "facing" or "forward" or "ahead" => State.Facing,
                        "back" or "behind" => Facings.Turn(State.Facing, 2),
                        "left" => Facings.Turn(State.Facing, -1),
                        "right" => Facings.Turn(State.Facing, 1),
                        _ => null,
                    };
                    if (resolvedDir is not Facing dir)
                    {
                        facts.Add(new RefusedFact($"{spell.Name} needs a direction (north, east, south, west, facing, back, left, or right), not '{parts[0]}'."));
                        return false;
                    }

                    worldTarget = new WorldSpellTarget(WorldTargetKind.Direction, Facings.Name(dir), Key: extraArg, DoorDirection: dir);
                    recordedTargetName = extraArg is not null ? $"{Facings.Name(dir)} ({extraArg})" : Facings.Name(dir);
                    break;
                }
                case "argument":
                {
                    string arg = targetToken?.Trim() ?? string.Empty;
                    worldTarget = new WorldSpellTarget(WorldTargetKind.Argument, arg, Key: arg.Length > 0 ? arg : null);
                    recordedTargetName = arg.Length > 0 ? arg : null;
                    break;
                }
                case "object":
                case "door":
                case "character":
                case "item":
                case "world":
                {
                    Creature previewCaster = caster.ToCreature();
                    Evaluator previewEval = new(Rules, dice);
                    int range = field.TryGetProperty("range", out _)
                        ? Math.Max(0, (int)decimal.Truncate(CampaignRunner.Located(spell, "$.field.range", () => previewEval.Evaluate(
                            Rules.Expression(spell, "$.field.range"), runner.Operations.Scope(previewCaster) with { SpellPower = chosenPower, SpellMaxPower = powerBounds.Max, Spell = spell }).Number)))
                        : 1;
                    bool requiresLos = !field.TryGetProperty("requires_los", out JsonElement losEl) || losEl.GetBoolean();
                    if (!WorldSpellOperations.TryResolveTarget(runner, spell, targetMode, targetToken, caster, member, range, requiresLos, out WorldSpellTarget resolvedWorld, out string targetRefusal))
                    {
                        facts.Add(new RefusedFact(targetRefusal));
                        return false;
                    }

                    worldTarget = resolvedWorld;
                    recordedTargetName = string.IsNullOrWhiteSpace(resolvedWorld.Label) ? null : resolvedWorld.Label;
                    break;
                }
            }
        }
        else
        {
            if (targetMember is int tm && tm >= 1 && tm <= State.Party.Count)
            {
                Character recipient = State.Party[tm - 1];
                recipients.Add((recipient, tm));
                recordedTargetMember = tm;
                recordedTargetName = recipient.Name;
            }
            else if (!string.IsNullOrWhiteSpace(targetToken))
            {
                recordedTargetName = targetToken.Trim();
            }
        }

        Creature casterCreature = caster.ToLiveCreature();
        Evaluator evaluator = new(Rules, dice);
        List<(Definition Track, decimal Amount, decimal Left)> spent = [];
        if (!ignoreCosts)
        {
            bool needsPreparing = CharacterRules.NeedsPreparing(Rules, caster, spell);
            List<Definition> preparedLeft = needsPreparing ? CharacterRules.PreparedLeft(Rules, caster) : [];
            if (needsPreparing && !preparedLeft.Contains(spell))
            {
                facts.Add(new RefusedFact($"{caster.Name} has no prepared copy of {spell.Name} left."));
                return false;
            }

            if (!SpellItemCosts.CanPay(Rules, State, caster, spell, out string? itemReason))
            {
                facts.Add(new RefusedFact(itemReason!));
                return false;
            }

            Dictionary<string, decimal> poolCosts = SpellPower.EvaluatePoolCosts(Rules, casterCreature, spell, chosenPower, powerBounds.Max, dice);
            if (!SpellPower.CanPayPools(casterCreature, caster.Name, spell, poolCosts, out string? poolReason))
            {
                facts.Add(new RefusedFact(poolReason!));
                return false;
            }

            List<(Definition Track, decimal Amount)> prices = [];
            if (spell.Json.TryGetProperty("cost", out JsonElement cost))
            {
                Scope costScope = new(casterCreature, null, SpellPower: chosenPower, SpellMaxPower: powerBounds.Max, Spell: spell);
                foreach (JsonProperty entry in cost.EnumerateObject())
                {
                    Definition track = Rules.Reference(spell, $"$.cost.{entry.Name}");
                    decimal amount = CampaignRunner.Located(spell, $"$.cost.{entry.Name}", () => Math.Max(0, evaluator.Evaluate(
                        Rules.Expression(spell, $"$.cost.{entry.Name}"), costScope).Number));
                    decimal left = evaluator.TrackCurrent(casterCreature, track);
                    if (left < amount)
                    {
                        facts.Add(new RefusedFact($"{caster.Name} lacks enough {track.Name.ToLowerInvariant()} to cast {spell.Name} ({left} left, needs {amount})."));
                        return false;
                    }

                    prices.Add((track, amount));
                }
            }

            foreach ((Definition track, decimal amount) in prices)
            {
                if (amount <= 0)
                {
                    continue;
                }

                decimal current = evaluator.TrackCurrent(casterCreature, track);
                decimal next = current - amount;
                casterCreature.Track(track.Id).Current = next;
                spent.Add((track, amount, next));
            }

            SpellPower.SpendPools(casterCreature, poolCosts);
            if (needsPreparing)
            {
                preparedLeft.Remove(spell);
                caster.Prepared = preparedLeft;
            }

            SpellItemCosts.Spend(Rules, State, caster, spell);
        }

        // Commit any caller-owned admission cost (such as device item charges) BEFORE running
        // spell effects or field.event so a spell that starts combat or moves items sees the
        // already-spent copy (R12010-2).
        onAdmitted?.Invoke();

        facts.Add(new SpellCastFact(member, caster.Name, spell, recordedTargetMember, recordedTargetName, spent));
        runner.PartyStatus.RecordSpellSkillPractice(caster, spell, dice, facts);

        SpellCastRollOutcome outcome = SpellPower.RollOutcome(Rules, caster.ToCreature(), spell, chosenPower, powerBounds.Max, dice);
        if (!outcome.Succeeded)
        {
            facts.Add(new TextFact(outcome.Backfired
                ? $"{caster.Name}'s {spell.Name} backfires!"
                : $"{caster.Name}'s {spell.Name} fizzles."));
            if (outcome.Backfired
                && spell.Json.TryGetProperty("power", out JsonElement powerBlock)
                && powerBlock.TryGetProperty("backfire_operations", out JsonElement backfireOps))
            {
                runner.Operations.Apply(spell, "$.power.backfire_operations", backfireOps, caster, member, dice, facts, null, caster, member, spellPower: chosenPower, spellMaxPower: powerBounds.Max, spell: spell);
            }
        }

        string targetLabel = recordedTargetName ?? "";
        string targetId = recordedTargetMember is int targeted ? State.Party[targeted - 1].Id : "";
        string rawArg = targetToken?.Trim() ?? "";
        string facingName = Facings.Name(State.Facing);

        bool contextHookClaimed = runner.Context(dice, facts).TryAsk(
            Sdk.RpgHooks.SpellCastContext,
            new Sdk.SpellCastContextQuery(
                normalizedContext,
                caster.Name,
                caster.Id,
                spell.QualifiedId,
                chosenPower,
                powerBounds.Max,
                outcome.Succeeded,
                outcome.Backfired,
                targetLabel,
                targetId,
                rawArg,
                State.Area.QualifiedId,
                State.X,
                State.Y,
                facingName),
            out Sdk.SpellCastContextAnswer? contextAnswer);
        if (contextHookClaimed && contextAnswer is null)
        {
            return false;
        }

        bool handledByScript = contextAnswer?.Handled == true;
        if (!handledByScript && outcome.Succeeded && hasField && normalizedContext == "field")
        {
            bool hookClaimed = runner.Context(dice, facts).TryAsk(
                Sdk.RpgHooks.SpellFieldCast,
                new Sdk.SpellFieldCastQuery(caster.Name, caster.Id, spell.QualifiedId, targetLabel, targetId, rawArg, State.Area.QualifiedId, State.X, State.Y, facingName),
                out Sdk.SpellFieldCastAnswer? hookAnswer);
            if (hookClaimed && hookAnswer is null)
            {
                return false;
            }

            handledByScript = hookAnswer?.Handled == true;
        }

        if (!handledByScript && outcome.Succeeded && hasField && normalizedContext == "field")
        {
            if (field.TryGetProperty("text", out JsonElement textValue) && textValue.GetString() is string text && !string.IsNullOrWhiteSpace(text))
            {
                facts.Add(new TextFact(text));
            }

            if (field.TryGetProperty("operations", out JsonElement operations))
            {
                decimal? durationDays = null;
                if (field.TryGetProperty("duration_days", out _))
                {
                    Creature updatedCaster = caster.ToCreature();
                    durationDays = CampaignRunner.Located(spell, "$.field.duration_days", () =>
                    {
                        decimal days = evaluator.Evaluate(
                            Rules.Expression(spell, "$.field.duration_days"),
                            runner.Operations.Scope(updatedCaster) with { SpellPower = chosenPower, SpellMaxPower = powerBounds.Max, Spell = spell }).Number;
                        if (days < 0)
                        {
                            throw new ExpressionException("A field spell condition duration must be nonnegative fictional campaign days.", 0);
                        }

                        return days;
                    });
                }

                long? durationSteps = null;
                if (field.TryGetProperty("duration_steps", out _))
                {
                    Creature updatedCaster = caster.ToCreature();
                    durationSteps = CampaignRunner.Located(spell, "$.field.duration_steps", () =>
                    {
                        decimal steps = evaluator.Evaluate(
                            Rules.Expression(spell, "$.field.duration_steps"),
                            runner.Operations.Scope(updatedCaster) with { SpellPower = chosenPower, SpellMaxPower = powerBounds.Max, Spell = spell }).Number;
                        if (steps < 0)
                        {
                            throw new ExpressionException("A field spell step duration must be nonnegative.", 0);
                        }

                        return (long)decimal.Truncate(steps);
                    });
                }

                if (recipients.Count == 0)
                {
                    runner.Operations.Apply(spell, "$.field.operations", operations, caster, member, dice, facts, durationDays, caster, member, durationSteps, worldTarget: worldTarget, spellPower: chosenPower, spellMaxPower: powerBounds.Max, spell: spell);
                }
                else
                {
                    foreach ((Character recipient, int recipientMember) in recipients)
                    {
                        runner.Operations.Apply(spell, "$.field.operations", operations, recipient, recipientMember, dice, facts, durationDays, caster, member, durationSteps, worldTarget: worldTarget, spellPower: chosenPower, spellMaxPower: powerBounds.Max, spell: spell);
                    }
                }
            }

            runner.ApplyFieldUtilities(field, dice, facts);

            if (field.TryGetProperty("event", out _))
            {
                Definition chained = Rules.Reference(spell, "$.field.event");
                runner.Chain.Run(chained, dice, facts);
            }
        }

        runner.Context(dice, facts).Raise(
            Sdk.RpgHooks.SpellCast,
            new Sdk.SpellCastRaised(
                caster.Name,
                caster.Id,
                spell.QualifiedId,
                targetLabel,
                targetId,
                rawArg,
                State.Area.QualifiedId,
                State.X,
                State.Y,
                facingName,
                handledByScript,
                normalizedContext,
                chosenPower,
                outcome.Succeeded,
                outcome.Backfired));
        return true;
    }

    /// <summary>
    /// Sets the copies <paramref name="member"/> (1-based) memorises each day,
    /// in order: an empty list memorises its known spells in order. During an
    /// adventure the copies left stay as they are, and the new list is
    /// prepared at the next rest that prepares spells.
    /// </summary>
    internal void Memorise(int member, IReadOnlyList<string> spellIds, List<PlayFact> facts)
    {
        if (!runner.Equipment.TryPartyMember(member, "memorise", out Character character, facts))
        {
            return;
        }

        List<ModuleDiagnostic> problems = [];
        if (!CharacterRules.SetMemorised(Rules, character, spellIds, problems, prepareNow: false))
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
            return;
        }

        facts.Add(new MemorisedFact(member, character.Name, CharacterRules.MemorisedPlan(Rules, character)));
    }

    /// <summary>A rest that prepares spells: each member prepares its memorised copies again.</summary>
    internal void PrepareAfterRest()
    {
        foreach (Character character in State.Party)
        {
            character.Prepared = null;
        }
    }
}
