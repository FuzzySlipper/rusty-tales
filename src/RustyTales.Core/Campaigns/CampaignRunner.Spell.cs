using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>One out-of-combat spell a character knows, its target mode and whether it can be cast right now.</summary>
public sealed record FieldSpellOffer(Definition Spell, string Target, bool CanCast, string? Reason);

public sealed partial class CampaignRunner
{
    /// <summary>Lists out-of-combat field spells known by a character, with current castability and refusal reason.</summary>
    public IReadOnlyList<FieldSpellOffer> FieldSpellsOf(Character character)
    {
        List<FieldSpellOffer> offers = [];
        foreach (Definition spell in character.Spells)
        {
            if (!spell.Json.TryGetProperty("field", out JsonElement field))
            {
                continue;
            }

            string target = field.GetProperty("target").GetString()!;
            string? reason = FieldSpellProblem(character, spell);
            offers.Add(new FieldSpellOffer(spell, target, reason is null, reason));
        }

        return offers;
    }

    private string? FieldSpellProblem(Character character, Definition spell)
    {
        if (IsAntiMagicAtParty())
        {
            return "Magic fails here: this place is an anti-magic zone.";
        }

        if (CharacterRules.NeedsPreparing(_rules, character, spell)
            && !CharacterRules.PreparedLeft(_rules, character).Contains(spell))
        {
            return $"{character.Name} has no prepared copy of {spell.Name} left.";
        }

        if (!spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            return null;
        }

        Creature creature = character.ToCreature();
        Evaluator evaluator = new(_rules, null);
        foreach (JsonProperty entry in cost.EnumerateObject())
        {
            Definition track = _rules.Reference(spell, $"$.cost.{entry.Name}");
            CompiledExpression expression = _rules.Expression(spell, $"$.cost.{entry.Name}");
            if (RuleSetBuilder.ContainsDice(expression.Root))
            {
                continue;
            }

            decimal price = Math.Max(0, evaluator.Evaluate(expression, new Scope(creature, null)).Number);
            decimal left = evaluator.TrackCurrent(creature, track);
            if (left < price)
            {
                return $"{character.Name} lacks enough {track.Name.ToLowerInvariant()} ({left} left, needs {price}).";
            }
        }

        return null;
    }

    private void Cast(int member, string spellId, int? targetMember, DiceRoller dice, List<PlayFact> facts, string? targetToken = null)
    {
        if (IsAntiMagicAtParty())
        {
            facts.Add(new RefusedFact("magic fails here: this place is an anti-magic zone."));
            return;
        }

        if (!Equipment.TryPartyMember(member, "cast", out Character caster, facts))
        {
            return;
        }

        if (_rules.Find(DefinitionTypes.Spell, spellId, out string? problem) is not Definition spell)
        {
            facts.Add(new RefusedFact($"{problem ?? $"There is no spell '{spellId}'."} Use cast <member> <spell-id> [target]."));
            return;
        }

        if (!caster.Spells.Contains(spell))
        {
            string known = caster.Spells.Count == 0
                ? $"{caster.Name} knows no spells."
                : $"{caster.Name}'s spells: {string.Join(", ", caster.Spells.Select(s => s.Id))}.";
            facts.Add(new RefusedFact($"{caster.Name} does not know {spell.Name}. {known}"));
            return;
        }

        if (!spell.Json.TryGetProperty("field", out JsonElement field))
        {
            if (TryCastOnMapSpell(member, caster, spell, targetToken, dice, facts))
            {
                return;
            }

            facts.Add(new RefusedFact($"{spell.Name} can't be cast outside combat."));
            return;
        }

        string targetMode = field.GetProperty("target").GetString()!;
        List<(Character Character, int Member)> recipients = [];
        int? recordedTargetMember = null;
        string? recordedTargetName = null;

        switch (targetMode)
        {
            case "ally":
            {
                if (targetMember is not int chosen)
                {
                    facts.Add(new RefusedFact($"{spell.Name} needs a target party member: cast {member} {spell.Id} <target>."));
                    return;
                }

                if (!Equipment.TryPartyMember(chosen, "cast", out Character recipient, facts))
                {
                    return;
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
                    return;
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
                    return;
                }

                recipients.AddRange(_state.Party.Select((partyMember, index) => (partyMember, index + 1)));
                recordedTargetName = "the party";
                break;
            }
            case "none":
            {
                if (targetMember is not null)
                {
                    facts.Add(new RefusedFact($"{spell.Name} takes no target member: cast {member} {spell.Id}."));
                    return;
                }

                break;
            }
        }

        bool needsPreparing = CharacterRules.NeedsPreparing(_rules, caster, spell);
        List<Definition> preparedLeft = needsPreparing ? CharacterRules.PreparedLeft(_rules, caster) : [];
        if (needsPreparing && !preparedLeft.Contains(spell))
        {
            facts.Add(new RefusedFact($"{caster.Name} has no prepared copy of {spell.Name} left."));
            return;
        }

        Creature casterCreature = caster.ToCreature();
        Evaluator evaluator = new(_rules, dice);
        List<(Definition Track, decimal Amount)> prices = [];
        if (spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            foreach (JsonProperty entry in cost.EnumerateObject())
            {
                Definition track = _rules.Reference(spell, $"$.cost.{entry.Name}");
                decimal amount = Located(spell, $"$.cost.{entry.Name}", () => Math.Max(0, evaluator.Evaluate(
                    _rules.Expression(spell, $"$.cost.{entry.Name}"), new Scope(casterCreature, null)).Number));
                decimal left = evaluator.TrackCurrent(casterCreature, track);
                if (left < amount)
                {
                    facts.Add(new RefusedFact($"{caster.Name} lacks enough {track.Name.ToLowerInvariant()} to cast {spell.Name} ({left} left, needs {amount})."));
                    return;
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

        if (spent.Count > 0)
        {
            SyncCharacter(caster, casterCreature);
        }

        if (needsPreparing)
        {
            preparedLeft.Remove(spell);
            caster.Prepared = preparedLeft;
        }

        facts.Add(new SpellCastFact(member, caster.Name, spell, recordedTargetMember, recordedTargetName, spent));
        RecordSpellSkillPractice(caster, spell, dice, facts);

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
                durationDays = Located(spell, "$.field.duration_days", () =>
                {
                    decimal days = evaluator.Evaluate(
                        _rules.Expression(spell, "$.field.duration_days"),
                        SceneScope(updatedCaster)).Number;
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
                durationSteps = Located(spell, "$.field.duration_steps", () =>
                {
                    decimal steps = evaluator.Evaluate(
                        _rules.Expression(spell, "$.field.duration_steps"),
                        SceneScope(updatedCaster)).Number;
                    if (steps < 0)
                    {
                        throw new ExpressionException("A field spell step duration must be nonnegative.", 0);
                    }

                    return (long)decimal.Truncate(steps);
                });
            }

            foreach ((Character recipient, int recipientMember) in recipients)
            {
                ApplySceneOperations(spell, "$.field.operations", operations, recipient, recipientMember, dice, facts, durationDays, caster, member, durationSteps);
            }
        }

        ApplyFieldUtilities(field, dice, facts);
    }

    internal void ApplyFieldUtilities(JsonElement field, DiceRoller dice, List<PlayFact> facts)
    {
        if (field.TryGetProperty("locate", out JsonElement locate) && locate.GetBoolean())
        {
            facts.Add(Look());
        }

        if (field.TryGetProperty("locate_stranded", out JsonElement locateStranded) && locateStranded.GetBoolean())
        {
            if (_state.Stranded.Count == 0)
            {
                facts.Add(new TextFact("No stranded adventurers are detected in the dungeon."));
            }
            else
            {
                foreach (var group in _state.Stranded.GroupBy(entry => (entry.Area, entry.X, entry.Y)))
                {
                    facts.Add(new StrandedFact(
                        group.Key.Area.Name,
                        group.Key.X,
                        group.Key.Y,
                        group.Select(entry => entry.Character.Name).ToList()));
                }
            }
        }

        if (field.TryGetProperty("return_to_start", out JsonElement returnToStart) && returnToStart.GetBoolean())
        {
            Definition startArea = _rules.Reference(_state.Campaign, "$.start.area");
            string startEntry = _state.Campaign.Json.GetProperty("start").GetProperty("entry").GetString()!;
            ClearPresentation();
            PlaceAt(_state, startArea, startArea.Json.GetProperty("entries").GetProperty(startEntry));
            SnapScheduledActors(_state.Area);
            if (CellFlag(_state.Area, _state.X, _state.Y, "spinner"))
            {
                _state.Facing = (Facing)(dice.Roll(1, 4) - 1);
            }

            facts.Add(new ArrivedFact(startArea.Name, _state.X, _state.Y, _state.Facing));
            if (CellFlag(_state.Area, _state.X, _state.Y, "antimagic"))
            {
                DispelAntiMagicConditions(facts);
            }
        }
    }
}
