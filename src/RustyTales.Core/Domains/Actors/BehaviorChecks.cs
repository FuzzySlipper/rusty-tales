using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Checks that the places a character's behaviour names are on their maps and can be stood on.</summary>
internal static class BehaviorChecks
{
    public static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Character))
        {
            if (!definition.TryGet("behavior", out JsonElement behavior))
            {
                continue;
            }

            Definition? home = rules.TryReference(definition, "$.position.area");
            if (home is not null && behavior.TryGetProperty("movement", out JsonElement movement) && movement.GetString() != "still"
                && ClockOf(rules, home) is AreaClock.RealTime or AreaClock.Stepped or AreaClock.Superhot
                && !behavior.TryGetProperty("body", out _) && Tactics.TacticsArea.Find(rules, home.QualifiedId)?.PeopleBody is null)
            {
                Error(definition, "$.behavior.movement", $"{home.QualifiedId} runs on a clock, where whoever walks needs a body. Name one in behavior.body, or for everyone there in people.body of the area's tactics definition (see `tales schema tactics`), or leave movement out.");
            }

            if (home is not null && Placing.Written(rules, definition) is Characters.CharacterPosition lives)
            {
                CheckTile(definition, "$.position", home, lives.X, lives.Y);
            }

            CheckWaypoints(definition, behavior, "$.behavior", home);
            if (!behavior.TryGetProperty("schedule", out JsonElement schedule))
            {
                continue;
            }

            for (int index = 0; index < schedule.GetArrayLength(); index++)
            {
                JsonElement slot = schedule[index];
                string path = $"$.behavior.schedule[{index}]";
                Definition? area = rules.TryReference(definition, $"{path}.area") ?? home;
                bool names = slot.TryGetProperty("at", out _) || slot.TryGetProperty("entry", out _);
                bool present = !slot.TryGetProperty("present", out JsonElement shown) || shown.GetBoolean();
                if (area is null)
                {
                    if (names)
                    {
                        Error(definition, path, "This part of the schedule names a place but no area, and the character has no position to take one from.");
                    }

                    continue;
                }

                if (names)
                {
                    if (Placing.Read(rules, slot, area, out string? problem) is Characters.CharacterPosition place)
                    {
                        CheckTile(definition, path, area, place.X, place.Y);
                    }
                    else
                    {
                        Error(definition, path, problem!);
                    }
                }
                else if (present && area != home)
                {
                    Error(definition, path, $"This part of the schedule is spent in {area.QualifiedId}; give at or entry there.");
                }

                CheckWaypoints(definition, slot, path, area);
            }
        }

        void CheckWaypoints(Definition definition, JsonElement json, string path, Definition? area)
        {
            if (area is null || !json.TryGetProperty("waypoints", out JsonElement waypoints))
            {
                return;
            }

            AreaMap map = AutoTiler.MapOf(rules, area);
            for (int index = 0; index < waypoints.GetArrayLength(); index++)
            {
                (int x, int y) = (waypoints[index][0].GetInt32(), waypoints[index][1].GetInt32());
                string at = $"{path}.waypoints[{index}]";
                if (map.Contains(x, y))
                {
                    CheckTile(definition, at, area, x, y);
                }
                else
                {
                    Error(definition, at, $"[{x}, {y}] is outside {area.QualifiedId}, which is {map.Width} wide and {map.Height} high.");
                }
            }
        }

        void CheckTile(Definition definition, string path, Definition area, int x, int y)
        {
            if (!area.Json.TryGetProperty("map", out _) && rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap) && !tilemap.IsPotentiallyPassable(x, y))
            {
                Error(definition, path, $"Nobody can stand at [{x}, {y}] in {area.QualifiedId}: its tile is impassable.");
            }
        }

        void Error(Definition definition, string path, string message)
        {
            (string module, string file, string at) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic("character.behavior", message, module, file, at));
        }
    }

    private static string? ClockOf(RuleSet rules, Definition area)
    {
        if (!area.Json.TryGetProperty("clock", out JsonElement clock)
            && rules.OfType(DefinitionTypes.Campaign).FirstOrDefault(campaign => campaign.Module == area.Module)?.Json.TryGetProperty("clock", out clock) != true)
        {
            return null;
        }

        return clock.TryGetProperty("mode", out JsonElement mode) ? mode.GetString() : null;
    }
}
