using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Conditions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Characters who stay for a while (#12113): walkthrough 4 of the character model, where an area NPC's imp follows
/// them, joins their fight and vanishes by the game clock, and what becomes of its things.
/// </summary>
public sealed class TemporaryTests
{
    private const string Mage = "tp-tale.yard.mage";

    [Theory]
    [InlineData("stepped")]
    [InlineData("turn")]
    public void ASummonFollowsItsSummonerIntoOtherAreas(string clock)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, clock);
        bool turns = clock == "turn";
        Character imp = Call(runner, turns ? "call 90000000 drop" : "call 60000 drop");
        Assert.Equal("mages", imp.Faction);
        (string, int, int) mage = At(runner, Mage), beside = At(runner, imp.Id);
        Assert.Equal((mage.Item1, 1), (beside.Item1, Math.Abs(mage.Item2 - beside.Item2) + Math.Abs(mage.Item3 - beside.Item3)));

        Do(runner, "send yard 1 0");
        for (int turn = 0; turn < 4; turn++)
        {
            Do(runner, turn % 2 == 0 ? "south" : "north");
        }

        beside = At(runner, imp.Id);
        Assert.Equal(("tp-tale:yard", 1), (beside.Item1, Math.Abs(1 - beside.Item2) + beside.Item3));
        runner = Reload(set, runner);
        Do(runner, "send cellar 1 0");
        Assert.Equal("tp-tale:cellar", At(runner, imp.Id).Area);
        if (turns)
        {
            return;
        }

        Do(runner, $"wait {59_999 - runner.State.Time.GameMs}ms");
        Assert.NotNull(Find(runner, imp.Id));
        Do(runner, "wait 1ms");
        Assert.Null(Find(runner, imp.Id));
        Assert.Equal($"{imp.Id} expired {Mage};", Say(runner, "log"));
    }

    /// <summary>12 of its 60 seconds are left as the fight starts, so it is gone as the second six-second round ends.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASummonLeavesAFightWhenItsTimeIsUp(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        string imp = Call(runner, "call 60000 vanish").Id;
        Do(runner, "wait 48s");
        Do(runner, "attack");
        Assert.Contains(imp, runner.State.PendingCombat!.Participants.Select(one => one.Id));
        for (int round = 1; round <= 2; round++)
        {
            Assert.Empty(runner.Advance(600_000, DeterministicRandom.Shared));
            Assert.NotNull(Find(runner, imp));
            EndTurn(runner);
            if (save)
            {
                runner = Reload(set, runner);
            }
        }

        Assert.Equal(60_000, runner.State.Time.GameMs);
        Assert.Null(Find(runner, imp));
        Assert.DoesNotContain(Decision(runner).Actions.SelectMany(action => action.Targets), target => target.Id == imp);
        Use(runner, "Smite", Mage);
        Assert.Null(runner.State.PendingCombat);
        Assert.Equal($"{imp} expired {Mage};", Say(runner, "log"));
    }

    [Fact]
    public void ASummonGoesBackBesideItsSummonerWhenAFightEndsInTime()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        string imp = Call(runner, "call 60000 vanish").Id;
        Do(runner, "wait 48s");
        Do(runner, "attack");
        EndTurn(runner);
        Use(runner, "Run");
        Assert.Null(runner.State.PendingCombat);
        long left = 60_000 - runner.State.Time.GameMs;
        Assert.InRange(left, 1, 6_000);
        runner = Reload(set, runner);
        (string, int, int) mage = At(runner, Mage), beside = At(runner, imp);
        Assert.Equal((mage.Item1, 1), (beside.Item1, Math.Abs(mage.Item2 - beside.Item2) + Math.Abs(mage.Item3 - beside.Item3)));
        Do(runner, $"wait {left - 1}ms");
        Assert.NotNull(Find(runner, imp));
        Do(runner, "wait 1ms");
        Assert.Null(Find(runner, imp));
    }

    /// <summary>What the hero calls up in a fight goes with the fight, unless it was given longer; then it is by their side in the next.</summary>
    [Theory]
    [InlineData("Call", false)]
    [InlineData("Call Long", true)]
    public void AFightsSummonOutlivesItOnlyWithTimeOfItsOwn(string action, bool stays)
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, "attack");
        Use(runner, action);
        Character imp = runner.State.Characters.AllCharacters.All.Single(character => character.Template?.Id == "imp");
        EndTurn(runner);
        Use(runner, "Run");
        Assert.Null(runner.State.PendingCombat);
        Assert.Equal(stays, Find(runner, imp.Id) is not null);
        if (stays)
        {
            Assert.Equal("tp-tale:yard", At(runner, imp.Id).Area);
            Do(runner, "attack");
            Assert.Equal(0, runner.State.PendingCombat!.Participants.Single(one => one.Id == imp.Id).Side);
            Use(runner, "Smite", Mage);
            Assert.Null(runner.State.PendingCombat);
            Assert.NotNull(Find(runner, imp.Id));
        }
    }

    /// <summary>What it carried lies where it stood, with what was inside and what was lit just as it was.</summary>
    [Theory]
    [InlineData("drop", 3)]
    [InlineData("vanish", 0)]
    public void ItsThingsDropOrVanishWithIt(string items, int left)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Character imp = Call(runner, $"call 20000 {items}");
        Definition Item(string id) => runner.Rules.Find(DefinitionTypes.Item, $"tp-rules:{id}", out _)!;
        Definition lit = runner.Rules.Find(DefinitionTypes.Condition, "tp-rules:lit", out _)!;
        ConditionSet burning = new();
        burning.Apply(lit, expiry: ConditionExpiry.SystemicGameMs(35_000), nextEmitGameMs: 30_000);
        imp.Pack.Add(ItemCopy.Default(Item("sack")).PutInContainer(0, ItemCopy.Default(Item("gem"))));
        imp.Pack.Add(ItemCopy.Default(Item("torch")).WithConditions(burning));
        imp.Balances["gold"] = 7;
        (string area, int x, int y) = At(runner, imp.Id);
        Do(runner, "wait 20s");
        runner = Reload(set, runner);
        Assert.Null(Find(runner, imp.Id));
        List<FloorItem> floor = [.. runner.State.FloorItems];
        Assert.Equal(left, floor.SelectMany(item => item.Copy.AllCopiesRecursive()).Count());
        Assert.All(floor, item => Assert.Equal((area, x, y), (item.Area.QualifiedId, item.X, item.Y)));
        Assert.Equal(items == "drop" ? 7 : 0, Find(runner, Mage)!.Balances.GetValueOrDefault("gold"));
        if (items == "drop")
        {
            ActiveCondition held = floor.Single(item => item.Copy.Item.Id == "torch").Copy.Conditions.Single();
            Assert.Equal((ConditionExpiry.SystemicGameMs(35_000), 30_000L), (held.Expiry, held.NextEmitGameMs));
            Do(runner, "wait 15s");
            Assert.Empty(runner.State.FloorItems.Single(item => item.Copy.Item.Id == "torch").Copy.Conditions);
        }
    }

    [Fact]
    public void AModuleCanKeepExtendAndSendAwayWhoeverIsTemporary()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Character imp = Call(runner, "call 1000 drop");
        Do(runner, "mercy");
        Do(runner, "wait 2s");
        Assert.NotNull(Find(runner, imp.Id));
        Assert.Equal($"null {Mage} drop", Say(runner, $"stay {imp.Id}"));
        Do(runner, $"dismiss {imp.Id}");
        Assert.Null(Find(runner, imp.Id));
        Assert.Contains("all that is left", Say(runner, "dismiss tp-tale.hero"), StringComparison.Ordinal);
        Assert.Contains("no character", Say(runner, "dismiss nobody"), StringComparison.Ordinal);
    }

    [Fact]
    public void ADefinitionCanSayHowLongSomeoneStays()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, "wait 5s");
        Do(runner, "spark");
        Do(runner, "wait 2999ms");
        Assert.NotNull(Find(runner, "tp-tale.spark.spark"));
        Do(runner, "wait 1ms");
        Assert.Null(Find(runner, "tp-tale.spark.spark"));
    }

    private static (string Area, int X, int Y) At(CampaignRunner runner, string id)
    {
        string[] words = Say(runner, $"where {id}").Split(' ');
        return (words[0], int.Parse(words[1], System.Globalization.CultureInfo.InvariantCulture), int.Parse(words[2], System.Globalization.CultureInfo.InvariantCulture));
    }

    private static Character Call(CampaignRunner runner, string command)
    {
        Do(runner, command);
        return runner.State.Characters.AllCharacters.All.Single(character => character.Template?.Id == "imp");
    }

    private static Character? Find(CampaignRunner runner, string id) => runner.State.Characters.AllCharacters.Find(id);

    private static CombatDecision Decision(CampaignRunner runner) => runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;

    private static void EndTurn(CampaignRunner runner)
    {
        CampaignCombatCommandResult result = runner.Fights.SubmitCombat(new CombatCommand.EndTurn(Decision(runner).ActorId), DeterministicRandom.Shared);
        Assert.True(result.Accepted, result.Reason);
    }

    private static void Use(CampaignRunner runner, string action, params string[] targets)
    {
        CombatDecision decision = Decision(runner);
        CampaignCombatCommandResult result = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision.ActorId, decision.Actions.Single(choice => choice.Name == action).Id, targets.Length == 0 ? [decision.ActorId] : targets),
            DeterministicRandom.Shared);
        Assert.True(result.Accepted, result.Reason);
    }

    private static void Do(CampaignRunner runner, string command)
    {
        foreach (PlayFact fact in runner.Execute(command, DeterministicRandom.Shared))
        {
            Assert.False(fact is ScriptRefusedFact or ScriptFailedFact or RefusedFact, $"{command}: {fact.Describe()}");
        }
    }

    private static string Say(CampaignRunner runner, string command) =>
        string.Join('\n', runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact is ScriptSaidFact said ? said.Text : fact.Describe()));

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
        Assert.True(state is not null && problems.Count == 0, string.Join(Environment.NewLine, problems));
        return new CampaignRunner(set.Rules!, state!) { DefaultCombatControl = runner.DefaultCombatControl };
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string clock = "stepped")
    {
        scratch.Module("tp-art", "assets");
        scratch.Module("tp-rules", "ruleset");
        scratch.Write("tp-rules/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "20" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "condition", "id": "lit", "name": "Lit", "every_seconds": 10, "after_seconds": 35, "emit": [{ "stimulus": "smoke", "amount": 1, "to": "cell" }] },
              { "type": "stimulus", "id": "smoke", "name": "Smoke" },
              { "type": "item", "id": "sack", "name": "Sack", "cost": 1, "currency": "gold", "weight": 1, "kind": "gear", "container": { "spaces": 4 } },
              { "type": "item", "id": "gem", "name": "Gem", "cost": 1, "currency": "gold", "weight": 1, "kind": "gear" },
              { "type": "item", "id": "torch", "name": "Torch", "cost": 1, "currency": "gold", "weight": 1, "kind": "gear" },
              { "type": "action", "id": "smite", "name": "Smite", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "50" }] },
              { "type": "action", "id": "run", "name": "Run", "cost": { "action": 1 }, "target": "self", "always": [{ "op": "flee" }] },
              { "type": "action", "id": "call", "name": "Call", "cost": { "action": 1 }, "target": "self", "always": [{ "op": "summon", "character": "imp" }] },
              { "type": "action", "id": "call_long", "name": "Call Long", "cost": { "action": 1 }, "target": "self", "always": [{ "op": "summon", "character": "imp", "lasts_ms": "10 * 60000" }] },
              { "type": "action", "id": "squeak", "name": "Squeak", "cost": { "action": 1 }, "target": "self", "always": [] },
              { "type": "character", "id": "imp", "name": "Imp", "vitals": { "tracks": { "hp": "5" } }, "stats": { "wit": 5 }, "combat": { "actions": [{ "action": "squeak" }] } },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 6, "track": "hp", "defeated": "self.hp <= 0", "dead": "self.hp <= 0",
                "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              }
            ]
            """);
        string path = scratch.Module("tp-tale", "campaign", requires: TempModules.Require("tp-rules", "^0.1.0") + ", " + TempModules.Require("tp-art", "^0.1.0"));
        scratch.Manifest("tp-tale", """
            { "format": 1, "id": "tp-tale", "kind": "campaign", "version": "0.1.0", "title": "Tale",
              "requires": [{ "id": "tp-rules", "version": "^0.1.0" }, { "id": "tp-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/tale.ts"], "state": { "log": "", "mercy": false } } }
            """);
        scratch.Write("tp-tale/scripts/out/tale.js", """
            const mage = "tp-tale.yard.mage";
            command("call", (words) => op({ op: "apply", creature: mage, do: { op: "summon", character: "tp-rules:imp", lasts_ms: words[1], items: words[2] } }));
            command("send", (words) => op({ op: "set_position", character: mage, position: { area: "tp-tale:" + words[1], at: [Number(words[2]), Number(words[3])] } }));
            command("attack", () => op({ op: "start_combat", against: [mage], combat: "tp-rules:fight" }));
            command("where", (words) => { const at = character(words[1]).position; say(at ? `${at.area} ${at.x} ${at.y}` : "nowhere 0 0"); });
            command("log", (words, state) => say(state.log));
            command("mercy", () => set("mercy", true));
            command("stay", (words) => { const stay = character(words[1]).temporary; say(`${stay.ends_ms} ${stay.bound_to} ${stay.items}`); });
            command("dismiss", (words) => op({ op: "set_temporary", character: words[1], lasts_ms: 0 }));
            command("spark", () => op({ op: "create_character", definition: "tp-tale:spark", key: "spark" }));
            on("character.removed", (event, state) => {
              set("log", `${state.log}${event.character} ${event.reason} ${event.bound_to};`);
              if (state.mercy && event.reason === "expired") op({ op: "set_temporary", character: event.character, lasts_ms: null });
            });
            """);
        scratch.Write("tp-tale/tale.json", $$"""
            [
              {
                "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "wit": 18 },
                "combat": { "actions": [{ "action": "tp-rules:smite" }, { "action": "tp-rules:run" }, { "action": "tp-rules:call" }, { "action": "tp-rules:call_long" }] }
              },
              { "type": "character", "id": "spark", "name": "Spark", "temporary": { "lasts_ms": 3000 } },
              {
                "type": "area", "id": "yard", "name": "Yard", "clock": { "mode": "{{clock}}" },
                "map": ["+--+--+--+--+--+", "|              |", "+  +  +  +  +  +", "|              |", "+--+--+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "characters": [{ "id": "mage", "name": "Mage", "position": { "at": [4, 0] }, "faction": { "id": "mages" }, "vitals": { "tracks": { "hp": "9" } }, "stats": { "wit": 9 }, "combat": { "actions": [{ "action": "tp-rules:squeak" }] } }]
              },
              { "type": "area", "id": "cellar", "name": "Cellar", "clock": { "mode": "stepped" }, "map": ["+--+--+--+", "|        |", "+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "campaign", "id": "tale", "name": "Tale", "clock": { "mode": "stepped", "step_ms": 500 }, "start": { "area": "yard", "entry": "start" }, "party": { "min": 1, "max": 3 }, "starting_party": ["hero"] }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(path, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3)) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
