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
            Definition previousArea = _state.Area;
            Definition startArea = _rules.Reference(_state.Campaign, "$.start.area");
            string startEntry = _state.Campaign.Json.GetProperty("start").GetProperty("entry").GetString()!;
            ClearPresentation();
            GridExploration.PlaceAt(_state, startArea, startArea.Json.GetProperty("entries").GetProperty(startEntry));
            Actors.SnapScheduled(_state.Area);
            if (Grid.CellFlag(_state.Area, _state.X, _state.Y, "spinner"))
            {
                _state.Facing = (Facing)(dice.Roll(1, 4) - 1);
            }

            facts.Add(new ArrivedFact(startArea.Name, _state.X, _state.Y, _state.Facing));
            SyncTactics(dice, facts);
            if (Grid.CellFlag(_state.Area, _state.X, _state.Y, "antimagic"))
            {
                Upkeep.DispelAntiMagicConditions(facts);
            }

            RaiseAreaEntered(previousArea.QualifiedId, startEntry, dice, facts);
        }
    }
}
