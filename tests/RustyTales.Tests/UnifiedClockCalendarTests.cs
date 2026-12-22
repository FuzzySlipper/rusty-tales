using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Unified game clock (#11674): ruleset calendar definitions, time scale, SceneLights sun sync,
/// discrete clock jumps (wait/rest/travel/train/advance_time), periodic boundary ticks, buff &amp;
/// timer expiries, shop restock &amp; area respawn, opening_hours gating, and dated journal history.
/// </summary>
public sealed class UnifiedClockCalendarTests
{
    [Fact]
    public void UnifiedClock_CalendarRealTimeJumpsExpiriesOpeningHoursAndDatedHistory()
    {
        using TempModules modules = new();
        modules.Module("enroth-art", "assets");
        modules.Module("enroth-rules", "ruleset");
        modules.Write("enroth-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              {
                "type": "calendar",
                "id": "enroth",
                "time_scale": 60,
                "minutes_per_hour": 60,
                "hours_per_day": 24,
                "days_per_month": 28,
                "daylight": { "sunrise": 6, "sunset": 20 },
                "start": { "year": 1168, "month": 1, "day": 1, "hour": 9, "minute": 0 },
                "periodic_tick_minutes": 5
              },
              {
                "type": "class",
                "id": "knight",
                "name": "Knight",
                "levels": [ { "xp": 0, "hp": "10" }, { "xp": 1000, "hp": "8" } ]
              },
              { "type": "condition", "id": "haste", "name": "Haste", "modifiers": [] },
              { "type": "condition", "id": "blessed", "name": "Blessed", "modifiers": [] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "array", "array": [14] },
              {
                "type": "item",
                "id": "potion",
                "name": "Potion",
                "kind": "consumable",
                "weight": 0.5,
                "cost": 10,
                "currency": "gold",
                "use": {
                  "operations": [
                    { "op": "apply_condition", "condition": "haste", "duration_ms": "120000" },
                    { "op": "journal_entry", "category": "alchemy", "title": "Haste Draught", "text": "Drank a haste potion." }
                  ]
                }
              },
              {
                "type": "resting",
                "id": "camp_rest",
                "unit": "hours",
                "restore": [ { "track": "hp", "amount": "5" } ]
              }
            ]
            """);

        string campDir = modules.Module("enroth-camp", "campaign", requires: $"{TempModules.Require("enroth-rules", "*")}, {TempModules.Require("enroth-art", "*")}");
        modules.Write("enroth-camp/campaign.json", """
            [
              {
                "type": "variable",
                "id": "potion_stock",
                "scope": "campaign",
                "value_type": "number",
                "initial": "3"
              },
              {
                "type": "campaign",
                "id": "enroth",
                "name": "Enroth Chronicle",
                "clock": { "mode": "real_time", "step_ms": 20 },
                "start": { "area": "town", "entry": "square" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["roland"],
                "hud": [
                  { "id": "date", "label": "Date", "value": "campaign.date", "slot": "top" }
                ]
              },
              {
                "type": "npc",
                "id": "roland",
                "character": {
                  "name": "Roland",
                  "creation": "enroth-rules:standard",
                  "levels": [ { "class": "enroth-rules:knight", "gain": 10 } ],
                  "experience": 0,
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 24, "max": 24 } },
                  "balances": { "gold": 500 },
                  "equipment": [],
                  "pack": [ { "item": "enroth-rules:potion" } ],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "town",
                "name": "Harmondale",
                "map": [
                  "+--+--+",
                  "|  D  |",
                  "+--+--+"
                ],
                "lighting": {
                  "ambient": "0.8",
                  "sun": { "time": "campaign.hour", "intensity": "2.0" }
                },
                "doors": [
                  {
                    "id": "guild_door",
                    "at": [0, 0],
                    "facing": "east",
                    "locked": false,
                    "opening_hours": {
                      "open": 20,
                      "close": 4,
                      "closed_text": "The Night Guild opens only between 20:00 and 04:00."
                    }
                  }
                ],
                "entries": {
                  "square": { "at": [0, 0], "facing": "east" }
                }
              },
              {
                "type": "area",
                "id": "wilds",
                "name": "Emerald Wilds",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": {
                  "trail": { "at": [0, 0], "facing": "north" }
                }
              },
              {
                "type": "event",
                "id": "apothecary",
                "kind": "shop",
                "text": "Welcome to the Apothecary!",
                "restock_days": 2,
                "opening_hours": {
                  "open": 6,
                  "close": 21,
                  "closed_days": ["Sunday"]
                },
                "items": [
                  { "item": "enroth-rules:potion", "stock": "potion_stock" }
                ]
              },
              {
                "type": "event",
                "id": "camp",
                "kind": "rest",
                "text": "You make camp for the night.",
                "resting": "enroth-rules:camp_rest",
                "periods": 8,
                "tracks": ["enroth-rules:hp"]
              },
              {
                "type": "event",
                "id": "coach_to_wilds",
                "kind": "travel",
                "area": "wilds",
                "entry": "trail",
                "days": "3",
                "currency": "gold",
                "cost": "20",
                "text": "The coach carries you across the hills."
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Assert.NotNull(rules.Calendar);

        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. Initial calendar date & sun evaluation: Monday, January 1, 1168 09:00 (daylight, sun up).
        CalendarDate start = runner.CurrentDate;
        Assert.Equal(1168, start.Year);
        Assert.Equal(1, start.Month);
        Assert.Equal(1, start.Day);
        Assert.Equal("Monday", start.WeekdayName);
        Assert.Equal(9, start.Hour);
        Assert.Equal(0, start.Minute);
        Assert.True(start.IsDaylight);
        AreaLighting morningLight = runner.Lighting.EvaluateLighting();
        Assert.NotNull(morningLight.Sun);
        Assert.True(morningLight.Sun!.Up);
        Assert.Equal("Monday, January 1, 1168 09:00", runner.EvaluateHud().Single(h => h.Id == "date").Value);

        // 2. Real-time progression with time_scale=60: wait 6s -> 6 game minutes -> crosses one 5-minute periodic tick!
        List<PlayFact> rtFacts = runner.Execute("wait 6s", DeterministicRandom.Shared);
        Assert.Contains(rtFacts, f => f is ClockPeriodicFact { PeriodIndex: 1 });
        Assert.Equal(9, runner.CurrentDate.Hour);
        Assert.Equal(6, runner.CurrentDate.Minute);
        Assert.True(state.ElapsedDays > 0m);

        // 3. Opening hours: shop is open at 09:06 on Monday; buy 1 potion (stock drops 3 -> 2), then leave.
        Definition shopEvt = rules.Find(DefinitionTypes.Event, "enroth-camp:apothecary", out _)!;
        List<PlayFact> openShop = runner.RunEvent(shopEvt, DeterministicRandom.Shared);
        Assert.Contains(openShop, f => f is ShopFact);
        runner.Execute("buy 1", DeterministicRandom.Shared);
        Assert.Equal(2m, state.Variables["potion_stock"].Number);
        runner.Execute("leave", DeterministicRandom.Shared);

        // Overnight door (20:00..04:00) is REFUSED during daytime (09:06).
        List<PlayFact> dayDoor = runner.Execute("open east", DeterministicRandom.Shared);
        Assert.Contains(dayDoor, f => f is RefusedFact r && r.Reason.Contains("Night Guild", StringComparison.Ordinal));

        // 4. Use potion: applies duration_ms=120000 (120 real seconds = 2 game hours at time_scale=60) + dated journal entry!
        List<PlayFact> useFacts = runner.Execute("use 1 potion", DeterministicRandom.Shared);
        Assert.Contains(useFacts, f => f is HistoryEntryFact h && h.Title == "Haste Draught" && h.Date.Contains("1168", StringComparison.Ordinal));
        Assert.Contains(state.Party[0].Conditions, c => c.Id == "haste");

        // 5. Discrete jump of 13 hours (09:06 -> 22:06): expires haste buff in O(1) AND crosses periodic ticks!
        long stepBeforeJump = state.Clock.Step;
        List<PlayFact> jumpFacts = runner.Execute("wait 13h", DeterministicRandom.Shared);
        Assert.Equal(stepBeforeJump, state.Clock.Step); // Did NOT run millions of 20ms steps!
        Assert.Contains(jumpFacts, f => f is ClockJumpedFact { Reason: "wait" });
        Assert.Equal(Enumerable.Range(2, 156).Select(index => (long)index), jumpFacts.OfType<ClockPeriodicFact>().Select(tick => tick.PeriodIndex));
        Assert.DoesNotContain(state.Party[0].Conditions, c => c.Id == "haste");
        Assert.Equal(22, runner.CurrentDate.Hour);
        Assert.False(runner.CurrentDate.IsDaylight);

        // Sun is now down (elevation 0) at 22:06!
        AreaLighting nightLight = runner.Lighting.EvaluateLighting();
        Assert.NotNull(nightLight.Sun);
        Assert.False(nightLight.Sun!.Up);

        // Shop is CLOSED at 22:06 with clear schedule feedback; overnight Night Guild door is OPEN!
        List<PlayFact> closedShop = runner.RunEvent(shopEvt, DeterministicRandom.Shared);
        Assert.Contains(closedShop, f => f is RefusedFact r && r.Reason.Contains("06:00", StringComparison.Ordinal) && r.Reason.Contains("21:00", StringComparison.Ordinal));
        List<PlayFact> nightDoor = runner.Execute("open east", DeterministicRandom.Shared);
        Assert.DoesNotContain(nightDoor, f => f is RefusedFact);

        // 6. Multi-hour rest (8h: 22:06 -> next morning 06:06 Tuesday) + multi-day travel (3d -> Friday) refreshes shop stock (2 -> 3)!
        Definition campEvt = rules.Find(DefinitionTypes.Event, "enroth-camp:camp", out _)!;
        runner.RunEvent(campEvt, DeterministicRandom.Shared);
        Assert.Equal("Tuesday", runner.CurrentDate.WeekdayName);
        Assert.Equal(6, runner.CurrentDate.Hour);

        Definition travelEvt = rules.Find(DefinitionTypes.Event, "enroth-camp:coach_to_wilds", out _)!;
        runner.RunEvent(travelEvt, DeterministicRandom.Shared);
        Assert.Equal("Friday", runner.CurrentDate.WeekdayName);
        Assert.Equal(3m, state.Variables["potion_stock"].Number); // Restocked after restock_days=2!

        // Jump 2 more days -> Sunday: shop refused due to closed_days: ["Sunday"] even during daytime (06:06)!
        runner.Execute("wait 2d", DeterministicRandom.Shared);
        Assert.Equal("Sunday", runner.CurrentDate.WeekdayName);
        List<PlayFact> sundayShop = runner.RunEvent(shopEvt, DeterministicRandom.Shared);
        Assert.Contains(sundayShop, f => f is RefusedFact r && r.Reason.Contains("Sunday", StringComparison.Ordinal));

        // 7. Journal overview & save/load round-trip preserve unified clock, JumpMs, GameMs, and dated history.
        JournalOverview journal = runner.EvaluateJournal();
        Assert.NotNull(journal.FormattedDate);
        Assert.Single(journal.History!);
        Assert.Contains(runner.FormatJournalLines(), line => line.Contains("Haste Draught", StringComparison.Ordinal));

        string savedJson = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "clock.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal(state.Time.GameMs, reloadedState.Time.GameMs);
        Assert.Equal(state.Clock.ElapsedMs, reloadedState.Clock.ElapsedMs);
        Assert.Equal(state.Clock.JumpMs, reloadedState.Clock.JumpMs);
        Assert.Single(reloadedState.Time.History);
        Assert.Equal("Haste Draught", reloadedState.Time.History[0].Title);
    }
}
