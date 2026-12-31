using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    private void CheckCharacters()
    {
        foreach (((Definition from, string path), Definition character) in _rules.References)
        {
            // A figure only draws it; everything else that names a character puts it in a party or a fight.
            if (character.Type == DefinitionTypes.Character && from.Type != DefinitionTypes.Figure && !character.TryGet("vitals", out _))
            {
                Error(from, "character.vitals", path, $"{character.QualifiedId} has no \"vitals\", so it can't fight or join a party. Give it \"vitals\", which may be empty when the ruleset computes every track.");
            }
        }

        foreach (Definition character in _rules.OfType(DefinitionTypes.Character))
        {
            CheckCombatSpells(character);
            if (character.TryGet("combat.partner", out JsonElement partner))
            {
                double chance = partner.GetProperty("chance").GetDouble();
                if (chance < 0 || chance > 1)
                {
                    Error(character, "character.partner", "$.combat.partner.chance", "Partner chance must be between 0 and 1.");
                }

                if (partner.TryGetProperty("row", out JsonElement rowEl) && rowEl.GetInt32() < 1)
                {
                    Error(character, "character.partner", "$.combat.partner.row", "A partner's row is a line on its side's board, 1 the leading line; it must be at least 1.");
                }
            }

            if (!character.Json.TryGetProperty("stats", out JsonElement stats))
            {
                continue;
            }

            foreach (JsonProperty stat in stats.EnumerateObject())
            {
                string path = $"$.stats.{stat.Name}";
                if (!_rules.TryExpression(character, path, out CompiledExpression? compiled))
                {
                    continue;
                }

                if (_rules.Stats.TryGetValue(stat.Name, out Stat? target) && target.Type != compiled!.Type)
                {
                    Error(character, "expression.type", path,
                        $"In '{compiled.Text}': stat '{stat.Name}' is {ExprTypes.Name(target.Type)}, but this gives a {ExprTypes.Name(compiled.Type)}.");
                }
                else if (_rules.TryExpression(character, path, out CompiledExpression? value) && Reads(value!.Root, stat.Name))
                {
                    Error(character, "modifier.loop", path, $"This stat reads self.{stat.Name}, so it would depend on itself. Give it a value or read other stats.");
                }
            }
        }
    }

    /// <summary>The spells a character casts by nature have an effect to cast and, when cast a number of times a day, at least one.</summary>
    private void CheckCombatSpells(Definition character)
    {
        if (!character.TryGet("combat.spells", out JsonElement spells))
        {
            return;
        }

        for (int index = 0; index < spells.GetArrayLength(); index++)
        {
            string path = $"$.combat.spells[{index}]";
            if (_rules.References.TryGetValue((character, $"{path}.spell"), out Definition? spell)
                && !spell.Json.TryGetProperty("effect", out _)
                && !Domains.SpellPower.SupportsContext(spell, "combat"))
            {
                Error(character, "character.combat-spell", $"{path}.spell", $"{spell.Name} has no effect to cast in combat. Give the spell an \"effect\" or \"contexts\": [\"combat\"] or leave it out.");
            }

            if (spells[index].TryGetProperty("per_day", out JsonElement perDay) && perDay.GetInt32() < 1)
            {
                Error(character, "character.combat-spell", $"{path}.per_day", "per_day must be at least 1; leave the spell out for none.");
            }
        }
    }

    /// <summary>At most one advancement definition, and class experience that matches it.</summary>
    private void CheckAdvancement()
    {
        List<Definition> all = _rules.OfType(DefinitionTypes.Advancement).ToList();
        foreach (Definition extra in all.Skip(1))
        {
            Error(extra, "advancement.duplicate", "$.id", $"A module set has at most one advancement definition, and {all[0].QualifiedId} is already one. Patch that one instead.");
        }

        Definition? advancement = all.FirstOrDefault();
        _rules.Advancement = advancement;
        string kind = advancement?.Json.TryGetProperty("kind", out JsonElement declaredKind) == true
            ? declaredKind.GetString()!
            : "experience";
        bool experience = kind == "experience";
        bool byCharacter = experience && advancement?.Json.TryGetProperty("experience", out JsonElement experienceMode) == true && experienceMode.GetString() == "character";
        if (advancement is not null && !advancement.Json.TryGetProperty("experience", out _) && experience)
        {
            Error(advancement, "advancement.experience", "$.experience", "An experience advancement needs experience \"class\", \"character\" or \"split\"; give it the field or choose kind milestone or improvement.");
        }

        if (advancement is not null && advancement.Json.TryGetProperty("class_change", out _) && (!experience || advancement.Json.GetProperty("experience").GetString() != "split"))
        {
            Error(advancement, "advancement.class-change", "$.class_change", "class_change applies to experience \"split\", where a character advances in its own classes; remove it or change the experience.");
        }

        if (advancement is not null)
        {
            if (kind != "experience" && advancement.Json.TryGetProperty("experience", out _))
            {
                Error(advancement, "advancement.experience", "$.experience", $"Kind {kind} does not use experience levels; remove \"experience\" or choose kind experience.");
            }

            if (kind == "milestone")
            {
                if (!advancement.Json.TryGetProperty("milestones", out JsonElement milestones))
                {
                    Error(advancement, "advancement.milestones", "$.milestones", "A milestone advancement needs milestone choices for its skill raises, swaps or features.");
                }
                else
                {
                    CheckMilestones(advancement, milestones);
                }
            }

            if (kind == "improvement")
            {
                if (!advancement.Json.TryGetProperty("improvement", out JsonElement improvement))
                {
                    Error(advancement, "advancement.improvement", "$.improvement", "An improvement advancement needs improvement checks for marked skills.");
                }
                else
                {
                    CheckImprovement(advancement, improvement);
                }
            }

            bool hasLevels = advancement.Json.TryGetProperty("levels", out _);
            if (byCharacter && !hasLevels)
            {
                Error(advancement, "advancement.levels", "$", "With experience \"character\", give \"levels\": the experience needed for each character level, starting with 0.");
            }

            if (advancement.Json.TryGetProperty("level_boosts", out JsonElement levelBoosts))
            {
                for (int index = 0; index < levelBoosts.GetArrayLength(); index++)
                {
                    if (_rules.References.TryGetValue((advancement, $"$.level_boosts[{index}].amounts"), out Definition? amounts)
                        && (amounts.Json.GetProperty("keys").GetArrayLength() != 1 || amounts.Json.GetProperty("keys")[0].GetProperty("type").GetString() != "number"
                            || amounts.Json.GetProperty("value").GetString() != "number"))
                    {
                        Error(advancement, "advancement.level-boosts", $"$.level_boosts[{index}].amounts", $"{amounts.QualifiedId} must have one number key (the score) and number values (the raise).");
                    }

                    // Character files record which attributes a level boosted, not by how much; one table lets loading undo them.
                    if (index > 0 && amounts is not null
                        && _rules.References.TryGetValue((advancement, "$.level_boosts[0].amounts"), out Definition? first) && first != amounts)
                    {
                        Error(advancement, "advancement.level-boosts", $"$.level_boosts[{index}].amounts", $"Every level boost uses one amounts table ({first.QualifiedId}), so a character's earlier scores can be worked out from its boosts.");
                    }
                }
            }

            if (experience && !byCharacter && hasLevels)
            {
                Error(advancement, "advancement.levels", "$.levels", "With experience \"class\", each class's levels[].xp decide levels; remove \"levels\" or set experience to \"character\".");
            }

            if (advancement.Json.TryGetProperty("xp_formula", out _) && (!experience || !byCharacter))
            {
                Error(advancement, "advancement.xp-formula", "$.xp_formula", "advancement.xp_formula applies only to experience \"character\"; put xp_formula on each class for experience \"class\" or \"split\".");
            }

            if (advancement.Json.TryGetProperty("max_level", out JsonElement advMaxEl))
            {
                if (advMaxEl.ValueKind == JsonValueKind.Number && advMaxEl.GetInt32() < 1)
                {
                    Error(advancement, "advancement.max-level", "$.max_level", "max_level must be at least 1.");
                }
                else if (advMaxEl.ValueKind == JsonValueKind.String
                    && _rules.TryExpression(advancement, "$.max_level", out CompiledExpression? advMaxExpr)
                    && ContainsDice(advMaxExpr!.Root))
                {
                    Error(advancement, "advancement.max-level", "$.max_level", "max_level expression must not roll dice.");
                }
            }

            if (advancement.Json.TryGetProperty("reclass", out JsonElement reclass))
            {
                bool hasCost = reclass.TryGetProperty("cost", out _);
                bool hasCurrency = reclass.TryGetProperty("currency", out _);
                if (hasCost != hasCurrency)
                {
                    Error(advancement, "advancement.reclass", "$.reclass", "reclass needs both \"cost\" and \"currency\", or neither for free class changes.");
                }
            }
        }

        if (!experience)
        {
            return;
        }

        foreach (Definition characterClass in _rules.OfType(DefinitionTypes.Class))
        {
            if (byCharacter && characterClass.Json.TryGetProperty("xp_formula", out _))
            {
                Error(characterClass, "class.xp-formula", "$.xp_formula", $"{advancement!.QualifiedId} sets experience by character level, so class xp_formula does not apply; put xp_formula on the advancement instead.");
            }

            if (characterClass.Json.TryGetProperty("max_level", out JsonElement classMaxEl))
            {
                if (classMaxEl.ValueKind == JsonValueKind.Number && classMaxEl.GetInt32() < 1)
                {
                    Error(characterClass, "class.max-level", "$.max_level", "max_level must be at least 1.");
                }
                else if (classMaxEl.ValueKind == JsonValueKind.String
                    && _rules.TryExpression(characterClass, "$.max_level", out CompiledExpression? classMaxExpr)
                    && ContainsDice(classMaxExpr!.Root))
                {
                    Error(characterClass, "class.max-level", "$.max_level", "max_level expression must not roll dice.");
                }
            }

            int index = 0;
            foreach (JsonElement level in characterClass.Json.GetProperty("levels").EnumerateArray())
            {
                bool hasXp = level.TryGetProperty("xp", out _);
                if (byCharacter && hasXp)
                {
                    Error(characterClass, "class.xp", $"$.levels[{index}].xp", $"{advancement!.QualifiedId} sets experience by character level, so class levels don't give \"xp\". Remove it.");
                }
                else if (!byCharacter && !hasXp)
                {
                    string why = advancement is null ? "Without an advancement definition" : $"With {advancement.QualifiedId}'s experience \"{advancement.Json.GetProperty("experience").GetString()}\"";
                    Error(characterClass, "class.xp", $"$.levels[{index}]", $"{why}, each class level needs \"xp\": the experience it takes.");
                }

                index++;
            }
        }
    }

    private void CheckMilestones(Definition advancement, JsonElement milestones)
    {
        if (milestones.TryGetProperty("skill_raise", out JsonElement raise))
        {
            if (raise.GetProperty("count").GetInt32() < 0)
            {
                Error(advancement, "advancement.milestones", "$.milestones.skill_raise.count", "A milestone raise count can't be negative.");
            }

            if (raise.GetProperty("amount").GetInt32() <= 0)
            {
                Error(advancement, "advancement.milestones", "$.milestones.skill_raise.amount", "A milestone raise amount must be greater than 0.");
            }
        }

        if (milestones.TryGetProperty("skill_swap", out JsonElement swap) && swap.GetProperty("count").GetInt32() < 0)
        {
            Error(advancement, "advancement.milestones", "$.milestones.skill_swap.count", "A milestone swap count can't be negative.");
        }

        if (milestones.TryGetProperty("feature", out JsonElement feature) && feature.GetProperty("count").GetInt32() < 0)
        {
            Error(advancement, "advancement.milestones", "$.milestones.feature.count", "A milestone feature count can't be negative.");
        }
    }

    private void CheckImprovement(Definition advancement, JsonElement improvement)
    {
        if (!improvement.TryGetProperty("checks", out JsonElement checks) || checks.GetArrayLength() == 0)
        {
            Error(advancement, "advancement.improvement", "$.improvement.checks", "An improvement advancement needs at least one skill check.");
            return;
        }

        HashSet<string> skills = [];
        for (int index = 0; index < checks.GetArrayLength(); index++)
        {
            string skill = checks[index].GetProperty("skill").GetString()!;
            if (!_rules.Stats.ContainsKey(skill))
            {
                Error(advancement, "advancement.improvement", $"$.improvement.checks[{index}].skill", $"'{skill}' is not a stat in this module set.");
            }
            else if (!skills.Add(skill))
            {
                Error(advancement, "advancement.improvement", $"$.improvement.checks[{index}].skill", $"Skill {skill} has more than one improvement check; give each skill one check.");
            }
        }
    }

    /// <summary>Every grant chooses at least one feature of a kind some feature has.</summary>
    private void CheckGrants()
    {
        HashSet<string> kinds = _rules.OfType(DefinitionTypes.Feature).Select(feature => feature.Json.GetProperty("kind").GetString()!).ToHashSet();
        foreach (Definition definition in _rules.Definitions)
        {
            List<(JsonElement Grants, string Path)> lists = [];
            if (definition.Type == DefinitionTypes.Advancement && definition.Json.TryGetProperty("grants", out JsonElement grants))
            {
                lists.Add((grants, "$.grants"));
            }
            else if (definition.Type == DefinitionTypes.Class)
            {
                int index = 0;
                foreach (JsonElement level in definition.Json.GetProperty("levels").EnumerateArray())
                {
                    if (level.TryGetProperty("grants", out JsonElement levelGrants))
                    {
                        lists.Add((levelGrants, $"$.levels[{index}].grants"));
                    }

                    index++;
                }
            }

            foreach ((JsonElement list, string path) in lists)
            {
                int index = 0;
                foreach (JsonElement grant in list.EnumerateArray())
                {
                    string at = $"{path}[{index}]";
                    index++;
                    bool hasKind = grant.TryGetProperty("kind", out JsonElement single);
                    bool hasKinds = grant.TryGetProperty("kinds", out JsonElement several);
                    if (hasKind == hasKinds)
                    {
                        Error(definition, "grant.kind", at, "A grant needs exactly one of \"kind\" (a feature kind) or \"kinds\" (several).");
                        continue;
                    }

                    List<(string Kind, string Path)> named = hasKind
                        ? [(single.GetString()!, $"{at}.kind")]
                        : several.EnumerateArray().Select((kind, number) => (kind.GetString()!, $"{at}.kinds[{number}]")).ToList();
                    foreach ((string kind, string kindPath) in named.Where(entry => !kinds.Contains(entry.Kind)))
                    {
                        string known = kinds.Count == 0 ? "No feature definitions are loaded." : $"Feature kinds: {string.Join(", ", kinds.Order(StringComparer.Ordinal))}.";
                        Error(definition, "grant.kind", kindPath, $"No feature has kind '{kind}', so nothing could fill this grant. {known}");
                    }

                    if (grant.TryGetProperty("count", out JsonElement count) && count.GetInt32() < 1)
                    {
                        Error(definition, "grant.count", $"{at}.count", "A grant chooses at least 1 feature.");
                    }
                }
            }
        }
    }
}
