using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>Combatants for fights that run outside a campaign, under IDs a test can name.</summary>
internal static class TestFighters
{
    public static Combatant Of(RuleSet rules, Character character, string id, int side)
    {
        character.Id = id;
        Combatant fighter = Combatant.FromCharacter(rules, character);
        fighter.Side = side;
        return fighter;
    }

    public static Combatant Of(RuleSet rules, Definition definition, string name, DiceRoller dice, string id, int side) =>
        Of(rules, Combatant.FromDefinition(rules, definition, name, new Evaluator(rules, dice)).Character, id, side);

    /// <summary>The ID of one of the fighters in the campaign's waiting fight, by the side they came on and their place in it, both from 1.</summary>
    public static string At(CampaignRunner runner, int side, int place) =>
        runner.State.PendingCombat!.Participants.Where(fighter => fighter.Side == side - 1).ElementAt(place - 1).Id;

    /// <summary>Who <paramref name="body"/>'s member <paramref name="member"/> is; without one, its only member.</summary>
    public static Character Member(this CampaignState state, TacticalBody body, string? member = null) =>
        state.Characters.AllCharacters.Find(member is null ? body.Members.Values.Single() : body.Members[member])!;

    /// <summary>Leaves <paramref name="fighter"/> nothing to do but <paramref name="uses"/>, once their fight has been made.</summary>
    public static void Only(Combatant fighter, params UseOption[] uses)
    {
        fighter.Uses.Clear();
        fighter.Uses.AddRange(uses);
    }

    /// <summary>Someone with no more than hit points and the stats given.</summary>
    public static Combatant Plain(RuleSet rules, string name, string id, int side, decimal hitPoints, decimal maximum, params (string Stat, decimal Value)[] stats)
    {
        Character character = new() { Name = name, Modules = [], Race = null };
        character.Tracks["hit_points"] = new TrackValue { Current = hitPoints, Max = maximum };
        foreach ((string stat, decimal value) in stats)
        {
            character.Attributes[stat] = value;
        }

        return Of(rules, character, id, side);
    }
}
