using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    internal void ApplyFieldUtilities(JsonElement field, DiceRoller dice, List<PlayFact> facts)
    {
        if (field.TryGetProperty("locate", out JsonElement locate) && locate.GetBoolean())
        {
            facts.Add(Grid.Look());
        }

        if (field.TryGetProperty("locate_stranded", out JsonElement locateStranded) && locateStranded.GetBoolean())
        {
            List<Character> stranded = _state.Stranded.Where(character => character.Position is not null).ToList();
            if (stranded.Count == 0)
            {
                facts.Add(new TextFact("No stranded adventurers are detected in the dungeon."));
            }
            else
            {
                foreach (var group in stranded.GroupBy(character => (character.Position!.Area, character.Position.X, character.Position.Y)))
                {
                    facts.Add(new StrandedFact(
                        group.Key.Area.Name,
                        group.Key.X,
                        group.Key.Y,
                        group.Select(character => character.Name).ToList()));
                }
            }
        }

        if (field.TryGetProperty("return_to_start", out JsonElement returnToStart) && returnToStart.GetBoolean())
        {
            MovePartyToArea(_rules.Reference(_state.Campaign, "$.start.area"), _state.Campaign.Json.GetProperty("start").GetProperty("entry").GetString()!, dice, facts);
        }
    }
}
