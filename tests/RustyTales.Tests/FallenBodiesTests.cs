using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// A corpse is the character: what they carried is on them, searching takes the real things, and someone who gets up
/// again has only what was left (#12109).
/// </summary>
public sealed class FallenBodiesTests
{
    private const string Room = "fb-camp:room";

    [Fact]
    public void SearchingTakesWhatTheCharacterCarriedAndRevivingDoesNotBringItBack()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        string rat = Member(runner, "rat", 0);
        IReadOnlyList<PlayFact> killed = runner.Execute($"hurt {rat} 50", DeterministicRandom.Shared);
        Assert.Contains(killed, fact => fact is CorpseDroppedFact { CorpseId: var id } && id == rat);
        Assert.Equal(5, runner.State.Party[0].Experience);

        runner = Reload(set, runner);
        Character fallen = Lying.In(runner.State, "rat");
        Assert.Equal((rat, true), (fallen.Id, fallen.Durable.Dead));
        Assert.Equal(["bone", "ring"], fallen.Pack.Select(item => item.Id).Order());
        Assert.Equal(["cap"], fallen.Equipment.Select(item => item.Id));

        // One thing by its place, then the rest. The party's own pack takes the very copy.
        fallen.Pack.Put(0, fallen.Pack.CopyAt(0)!.WithOwner("the rat"));
        Assert.DoesNotContain(runner.Execute($"take pack:{rat}:0", DeterministicRandom.Shared), fact => fact is RefusedFact);
        Assert.Contains(Carried(runner), copy => copy.Owner == "the rat");
        Assert.Contains(runner.Execute("loot", DeterministicRandom.Shared), fact => fact is CorpseLootedFact { ItemCount: 2, TotalCurrency: 7 });
        Assert.Equal(["bone", "cap", "ring"], Carried(runner).Select(copy => copy.Item.Id).Order());
        Assert.Equal(7, runner.State.Party[0].Balances["gold"]);
        Assert.Contains(runner.Execute("loot", DeterministicRandom.Shared), fact => fact is RefusedFact);

        Assert.Contains(runner.Execute($"raise {rat}", DeterministicRandom.Shared), fact => fact is BodyRoseFact { BodyId: "rat", X: 1, Y: 0 });
        TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
        Assert.Empty(tactics.Fallen);
        Assert.Equal(rat, tactics.Areas[Room]["rat"].Members.Values.Single());
        Character risen = runner.State.Characters.AllCharacters.Find(rat)!;
        Assert.Empty(risen.Pack);
        Assert.Empty(risen.Equipment);

        // Beaten again, it pays again, with loot rolled anew.
        runner.Execute($"hurt {rat} 50", DeterministicRandom.Shared);
        Assert.Equal(10, runner.State.Party[0].Experience);
        Assert.Equal(["bone"], Lying.In(runner.State, "rat").Pack.Select(item => item.Id));
    }

    [Fact]
    public void WhoeverGetsUpBringsTheBodyBackAndTheOthersAreNotPaidForTwice()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        string first = Member(runner, "pack", 0);
        string second = Member(runner, "pack", 1);
        runner.Execute($"hurt {first} 6", DeterministicRandom.Shared);
        Assert.Equal(0, runner.State.Party[0].Experience);
        runner.Execute($"hurt {second} 50", DeterministicRandom.Shared);
        Assert.Equal(10, runner.State.Party[0].Experience);

        // The first is only down, so healing is enough. The second is dead, and stays down in the body.
        runner.Execute($"mend {second}", DeterministicRandom.Shared);
        Assert.Single(TacticsDomain.StateOf(runner.State.Domains).Fallen);
        runner.Execute($"mend {first}", DeterministicRandom.Shared);
        Assert.Empty(TacticsDomain.StateOf(runner.State.Domains).Fallen);
        Assert.Contains(runner.Execute("loot", DeterministicRandom.Shared), fact => fact is RefusedFact);

        runner.Execute($"hurt {first} 50", DeterministicRandom.Shared);
        Assert.Equal(15, runner.State.Party[0].Experience);
        Character dead = runner.State.Characters.AllCharacters.Find(second)!;
        Assert.Equal(["bone", "ring"], dead.Pack.Select(item => item.Id).Order());
    }

    [Theory]
    [InlineData("vanish")]
    [InlineData("drop")]
    public void WhatNoOneTookVanishesOrDropsWhenTheBodyExpires(string unlooted)
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, unlooted);
        runner.Execute("summon", DeterministicRandom.Shared);
        string spawned = Member(runner, "extra", 0);
        string rat = Member(runner, "rat", 0);
        runner.Execute($"hurt {spawned} 50", DeterministicRandom.Shared);
        runner.Execute($"hurt {rat} 50", DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("wait 11s", DeterministicRandom.Shared), fact => fact is CorpseExpiredFact { CorpseId: var id } && id == rat);

        Assert.Empty(TacticsDomain.StateOf(runner.State.Domains).Fallen);
        Assert.Null(runner.State.Characters.AllCharacters.Find(spawned));
        Assert.Empty(runner.State.Characters.AllCharacters.Find(rat)!.Pack);
        List<string> ground = runner.State.FloorItems.Where(stack => (stack.X, stack.Y) == (1, 0)).Select(stack => stack.Copy.Item.Id).Order().ToList();
        Assert.Equal(unlooted == "drop" ? ["bone", "cap", "ring"] : [], ground);

        // Someone written in the area stays in the campaign, but its body is gone for good.
        Assert.False(TacticsDomain.StateOf(runner.State.Domains).Areas[Room].ContainsKey("rat"));
    }

    [Fact]
    public void AThiefsLootCanBeTakenBackInTheFightOrIsWonWithIt()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        runner.DefaultCombatControl = CombatControlMode.Manual;
        runner.State.Party[0].Pack.Add(Item(runner, "ring").WithOwner("hero"));
        runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, "fb-camp:ambush", out _)!, DeterministicRandom.Shared);
        Assert.Empty(Carried(runner));
        CombatObservation seen = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string thief = seen.Combatants.Single(member => member.Name == "Thief").Id;
        Assert.Contains(runner.State.Characters.AllCharacters.Find(thief)!.Pack.Copies, copy => copy.Owner == "hero");

        // Taken back, stolen again, and won with the fight.
        Use(runner, "Snatch", thief);
        Assert.Empty(Carried(runner));
        Assert.Contains(runner.State.Characters.AllCharacters.Find(thief)!.Pack.Copies, copy => copy.Owner == "hero");
        Use(runner, "Smite", thief);
        Assert.Null(runner.State.PendingCombat?.Continuation?.PendingDecision);
        Assert.Contains(Carried(runner), copy => copy.Owner == "hero");
        Assert.Equal(3, runner.State.Party[0].Balances["gold"]);
    }

    private static ItemCopy Item(CampaignRunner runner, string id) => ItemCopy.Default(runner.Rules.Find(DefinitionTypes.Item, $"fb-rules:{id}", out _)!);

    private static List<ItemCopy> Carried(CampaignRunner runner) =>
        runner.State.Party.SelectMany(member => member.Pack.Copies).Concat(runner.State.Inventory.Copies).ToList();

    private static string Member(CampaignRunner runner, string body, int index) =>
        TacticsDomain.StateOf(runner.State.Domains).Areas[Room][body].Members.Values.ElementAt(index);

    private static void Use(CampaignRunner runner, string action, params string[] targets)
    {
        CombatDecision decision = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
        CampaignCombatCommandResult result = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision.ActorId, decision.Actions.First(choice => choice.Name == action).Id, targets),
            DeterministicRandom.Shared);
        Assert.True(result.Accepted, result.Reason);
    }

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.True(state is not null && problems.Count == 0, string.Join(Environment.NewLine, problems));
        return new CampaignRunner(set.Rules!, state!);
    }

    private const string Script = """
        const on_one = (id, creature) => op({ op: "run_operations", operations: `fb-camp:${id}`, creature });
        command("hurt", (words) => { op({ op: "set_variable", variable: "fb-camp:force", value: Number(words[2]) }); on_one("hurt", words[1]); });
        command("mend", (words) => on_one("mend", words[1]));
        command("raise", (words) => on_one("raise", words[1]));
        command("summon", () => op({ op: "spawn_body", id: "extra", body: "fb-rules:rat_body", at: [2, 0], members: ["fb-rules:rat"] }));
        """;

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string unlooted = "vanish")
    {
        scratch.Module("fb-art", "assets");
        scratch.Module("fb-rules", "ruleset");
        string campaignPath = scratch.Module("fb-camp", "campaign", requires: TempModules.Require("fb-rules", "^0.1.0") + ", " + TempModules.Require("fb-art", "^0.1.0"));
        scratch.Manifest("fb-camp", """
            { "format": 1, "id": "fb-camp", "kind": "campaign", "version": "0.1.0", "title": "Bodies",
              "requires": [{ "id": "fb-rules", "version": "^0.1.0" }, { "id": "fb-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/bodies.ts"] } }
            """);
        scratch.Write("fb-camp/scripts/out/bodies.js", Script);
        scratch.Write("fb-rules/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "-10", "max": "20" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "slot", "id": "head", "name": "Head", "kinds": ["hat"] },
              { "type": "item", "id": "cap", "name": "Cap", "kind": "hat", "cost": 1, "currency": "gold", "weight": 1 },
              { "type": "item", "id": "ring", "name": "Ring", "kind": "tool", "cost": 1, "currency": "gold", "weight": 1 },
              { "type": "item", "id": "bone", "name": "Bone", "kind": "tool", "cost": 1, "currency": "gold", "weight": 1 },
              { "type": "loot-table", "id": "scraps", "name": "Scraps", "entries": [{ "item": "bone", "weight": 1 }] },
              { "type": "action", "id": "steal", "name": "Steal", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "transfer_item" }] },
              { "type": "action", "id": "snatch", "name": "Snatch", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "transfer_item" }] },
              { "type": "action", "id": "smite", "name": "Smite", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "amount": "50" }] },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 3, "track": "hp", "defeated": "self.hp <= 0", "dead": "self.hp <= -10",
                "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              },
              {
                "type": "character", "id": "rat", "name": "Rat", "vitals": { "tracks": { "hp": "5" } }, "stats": { "wit": 10 },
                "belongings": { "equipment": ["cap"], "pack": ["ring"], "balances": { "gold": 7 } },
                "combat": { "actions": [{ "action": "steal" }], "xp": 5, "loot_table": "scraps" }
              },
              {
                "type": "character", "id": "thief", "name": "Thief", "vitals": { "tracks": { "hp": "5" } }, "stats": { "wit": 20 },
                "belongings": { "balances": { "gold": 3 } }, "combat": { "actions": [{ "action": "steal" }] }
              },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 500, "turn_ms": 250, "actions": [] },
              { "type": "body", "id": "rat_body", "name": "Rat", "faction": "rats", "step_ms": 500, "turn_ms": 250, "actions": [] }
            ]
            """);
        scratch.Write("fb-camp/camp.json", $$"""
            [
              {
                "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "wit": 10 },
                "combat": { "actions": [{ "action": "fb-rules:snatch" }, { "action": "fb-rules:smite" }] }
              },
              {
                "type": "campaign", "id": "camp", "name": "Bodies", "clock": { "mode": "stepped", "step_ms": 500 },
                "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"]
              },
              { "type": "variable", "id": "force", "value_type": "number", "initial": "0" },
              { "type": "operations", "id": "hurt", "operations": [{ "op": "damage", "track": "fb-rules:hp", "amount": "campaign.var.force" }] },
              { "type": "operations", "id": "mend", "operations": [{ "op": "heal", "track": "fb-rules:hp", "amount": "20" }] },
              { "type": "operations", "id": "raise", "operations": [{ "op": "revive", "track": "fb-rules:hp", "amount": "5" }] },
              { "type": "encounter", "id": "thief", "name": "Thief", "members": [{ "character": "fb-rules:thief", "count": 1 }] },
              { "type": "event", "id": "ambush", "kind": "combat", "encounter": "thief", "combat": "fb-rules:fight" },
              {
                "type": "area", "id": "room", "name": "Room", "clock": { "mode": "stepped" }, "map": ["+--+--+--+", "|        |", "+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics", "id": "room_tactics", "area": "room", "corpse_ttl_ms": 10000, "unlooted": "{{unlooted}}",
                "bodies": [
                  { "id": "party", "body": "fb-rules:hero_body", "party": true },
                  { "id": "rat", "body": "fb-rules:rat_body", "name": "Rat", "at": [1, 0], "facing": "west", "members": [{ "character": "fb-rules:rat" }] },
                  { "id": "pack", "body": "fb-rules:rat_body", "name": "Pack", "at": [2, 0], "facing": "west", "members": [{ "character": "fb-rules:rat" }, { "character": "fb-rules:rat" }] }
                ]
              }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(campaignPath, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
