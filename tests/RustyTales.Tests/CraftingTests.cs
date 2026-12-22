using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Anyone can work at a recipe, from places a module names (#12113): walkthrough 8 of the character model, the
/// hinge, and what the work reports.
/// </summary>
public sealed class CraftingTests
{
    private const string Hero = "cr-town.hero";
    private const string Smith = "cr-town.smith";
    private const string Helper = "cr-town.helper";
    private const string FromCrew = "character:cr-town.smith party:cr-town.crew";

    [Fact]
    public void ASmithMakesAHingeFromTheCrewsIronAndNothingOfThePlayersIsTouched()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Do(runner, "hand pack iron");
        Do(runner, "hand pack iron");
        string player = Player(runner);

        // Only the player has iron, so the smith can't.
        Assert.Equal("false need 2x Iron (have 0). cr-rules:iron 2/0,cr-rules:hammer 1/1 cr-rules:stamina 3/10", Say(runner, $"plan {Smith} {FromCrew}"));
        Assert.Contains("need 2x Iron (have 0).", Say(runner, $"work {Smith} {FromCrew}"), StringComparison.Ordinal);
        Assert.Equal(10m, Who(runner, Smith).Tracks["stamina"].Current);

        Do(runner, "hand party:cr-town.crew iron");
        Do(runner, "hand party:cr-town.crew iron");
        Do(runner, "hand party:cr-town.crew iron");
        string saved = Saved(set, runner);
        Assert.Equal("true null cr-rules:iron 2/3,cr-rules:hammer 1/1 cr-rules:stamina 3/10", Say(runner, $"plan {Smith} {FromCrew}"));
        Assert.Equal(saved, Saved(set, runner));

        Assert.Contains(
            $"{Smith} cr-rules:hinge true spent cr-rules:iron 2 cr-rules:stamina 3 made cr-rules:hinge_item 1",
            Say(runner, $"work {Smith} {FromCrew}"),
            StringComparison.Ordinal);
        runner = Reload(set, runner);
        Character smith = Who(runner, Smith);
        Assert.Equal(["hinge_item"], smith.Pack.Copies.Select(copy => copy.Item.Id));
        Assert.Equal((7m, 1), (smith.Tracks["stamina"].Current, smith.SkillMarks.GetValueOrDefault("smithing")));
        Assert.Equal(["iron"], runner.State.Characters.AllCharacters.FindParty("cr-town.crew")!.Stash.Copies.Select(copy => copy.Item.Id));
        Assert.Equal(player, Player(runner));

        // The helper at the same bench gets their own answer.
        Assert.Contains("This takes a trained smith.", Say(runner, $"work {Helper} {FromCrew}"), StringComparison.Ordinal);
    }

    /// <summary>A failed check is an outcome: it is reported, and uses up the iron unless the recipe says otherwise.</summary>
    [Theory]
    [InlineData("botch", 0)]
    [InlineData("careful_botch", 2)]
    public void AFailedCheckIsReportedToo(string recipe, int left)
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, $"hand character:{Smith} iron");
        Do(runner, $"hand character:{Smith} iron");
        Assert.Contains($"{Smith} cr-rules:{recipe} false spent {(left == 0 ? "cr-rules:iron 2" : "")}", Say(runner, $"make {recipe}"), StringComparison.Ordinal);
        Character smith = Who(runner, Smith);
        Assert.Equal((left, 0), (smith.Pack.Copies.Count(copy => copy.Item.Id == "iron"), smith.SkillMarks.GetValueOrDefault("smithing")));
    }

    /// <summary>Supplies come from the places named, in that order, each counted once, and what is made goes where it is sent.</summary>
    [Fact]
    public void WorkUsesThePlacesItIsGivenAndPutsWhatItMakesWhereItIsTold()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, "hand floor:2,0 iron");
        Do(runner, "hand object:cr-town:forge@chest iron");
        Assert.Contains("have 1", Say(runner, $"work {Smith} floor:2,0 floor:2,0"), StringComparison.Ordinal);
        Assert.Contains("nowhere", Say(runner, $"work {Smith} nowhere"), StringComparison.Ordinal);
        Do(runner, $"deliver {Smith} floor:2,0 object:cr-town:forge@chest");
        Assert.Empty(runner.State.FloorItems);
        Assert.Equal(["hinge_item"], runner.AreaObjects.ContainerOf(runner.State.Area, "chest")!.Value.Contents.Select(copy => copy.Item.Id));

        // With no places named, someone works from what they carry.
        Assert.Contains("have 0", Say(runner, $"work {Smith}"), StringComparison.Ordinal);
        Do(runner, $"hand character:{Smith} iron");
        Do(runner, $"hand character:{Smith} iron");
        Do(runner, $"work {Smith}");
        Assert.Equal(["hinge_item"], Who(runner, Smith).Pack.Copies.Select(copy => copy.Item.Id));
        Do(runner, $"tire {Smith}");
        Assert.Contains("is down", Say(runner, $"work {Smith}"), StringComparison.Ordinal);
    }

    /// <summary>One place is one place, whatever it is called: its iron isn't counted twice.</summary>
    [Fact]
    public void APlaceNamedTwoWaysIsCountedOnce()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, "hand object:cr-town:forge@chest iron");
        const string TwoNames = "object:chest object:cr-town:forge@chest";
        Assert.Contains("have 1", Say(runner, $"plan {Smith} {TwoNames}"), StringComparison.Ordinal);
        Assert.Contains("have 1", Say(runner, $"work {Smith} {TwoNames}"), StringComparison.Ordinal);
        Do(runner, "hand floor:2,0 iron");
        Assert.Contains("have 1", Say(runner, $"work {Smith} floor:2,0 FLOOR:2,0"), StringComparison.Ordinal);
        Assert.Single(runner.AreaObjects.ContainerOf(runner.State.Area, "chest")!.Value.Contents);
    }

    /// <summary>All of what is made has to fit where it is sent, or nothing is used up.</summary>
    [Theory]
    [InlineData("object:box", "Box hasn't room for all of it (1 spaces).")]
    [InlineData("pack", "there is no room in the pack for Hinge.")]
    [InlineData("pack:1", "there is no room in the pack for Hinge.")]
    public void WhatIsMadeFitsTogetherOrNothingIsUsedUp(string to, string refusal)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, spaces: 2);
        Do(runner, "hand pack iron");
        Do(runner, $"hand character:{Smith} iron");
        Do(runner, $"hand character:{Smith} iron");
        Assert.Contains($"false {refusal}", Say(runner, $"pair plan {to}"), StringComparison.Ordinal);
        string before = Saved(set, runner);
        Assert.Contains(refusal, Say(runner, $"pair make {to}"), StringComparison.Ordinal);
        Assert.Equal(before, Saved(set, runner));

        // One space more, and both go in.
        Do(runner, "scrap");
        if (to != "object:box")
        {
            Do(runner, $"pair make {to}");
            Assert.Equal(["hinge_item", "hinge_item"], runner.State.Inventory.Copies.Select(copy => copy.Item.Id));
        }
    }

    /// <summary>
    /// Using up the supply frees a cell where the beam would fit, and there it would leave no room for the post. Both go
    /// where there was room before that, and neither to the smith.
    /// </summary>
    [Theory]
    [InlineData("iron", 1)]
    [InlineData("nails", 3)]
    public void WhatIsMadeStaysTogetherWhenItsSuppliesLeaveTheSamePack(string supply, int count)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, spaces: 8, columns: 4);
        Definition Item(string id) => set.Rules!.OfType(DefinitionTypes.Item).Single(item => item.Id == id);
        Pack pack = runner.State.Inventory;
        pack.Put(1, ItemCopy.Default(Item(supply)).WithCount(count));
        foreach (int cell in new[] { 2, 3, 5 })
        {
            pack.Put(cell, Item("hammer"));
        }

        int smiths = Who(runner, Smith).Pack.Count;
        Do(runner, $"frame {supply}");
        Assert.Equal(("post", "beam"), (pack[0]?.Id, pack[6]?.Id));
        Assert.Equal(count == 1 ? null : count - 1, pack.CopyAt(1)?.Count);
        Assert.Equal(smiths, Who(runner, Smith).Pack.Count);
    }

    /// <summary>The nails left of a stack stay in their cell, and don't slip under the beam laid beside them. Sent to someone, neither product lies over the other.</summary>
    [Theory]
    [InlineData("pack")]
    [InlineData("character:cr-town.helper")]
    public void NothingLiesUnderWhatIsMade(string to)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, spaces: 8, columns: 4);
        Pack pack = runner.State.Inventory;
        pack.Put(2, ItemCopy.Default(set.Rules!.OfType(DefinitionTypes.Item).Single(item => item.Id == "nails")).WithCount(3));
        Do(runner, $"frame nails {to}");
        Assert.Equal(("nails", 2), (pack[2]?.Id, pack.CopyAt(2)?.Count));
        Pack made = to == "pack" ? pack : Who(runner, "cr-town.helper").Pack;
        (int beam, int post) = to == "pack" ? (0, 3) : (0, 2);
        Assert.Equal(("beam", "post"), (made[beam]?.Id, made[post]?.Id));
        Assert.Equal(to == "pack" ? 3 : 2, made.Count);
    }

    /// <summary>The player's craft command is the same operation: it raises the same event and gives the same practice.</summary>
    [Fact]
    public void ThePlayersCraftCommandIsTheSameWork()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, "hand pack iron");
        Do(runner, "hand pack iron");
        Assert.Contains("needs Hammer", Say(runner, "craft hinge"), StringComparison.Ordinal);
        Do(runner, "hand pack hammer");
        Assert.Contains($"{Hero} cr-rules:hinge true spent cr-rules:iron 2 cr-rules:stamina 3 made cr-rules:hinge_item 1", Say(runner, "craft hinge"), StringComparison.Ordinal);
        Assert.Equal(["hammer", "hinge_item"], runner.State.Inventory.Copies.Select(copy => copy.Item.Id).Order(StringComparer.Ordinal));
        Assert.Equal(1, Who(runner, Hero).SkillMarks["smithing"]);
    }

    private static Character Who(CampaignRunner runner, string id) => runner.State.Characters.AllCharacters.Find(id)!;

    private static string Player(CampaignRunner runner)
    {
        Character hero = Who(runner, Hero);
        return $"{string.Join(' ', runner.State.Inventory.Copies.Select(copy => copy.Item.Id))} {hero.Experience} {hero.Tracks["stamina"].Current} {hero.SkillMarks.Count}";
    }

    /// <summary>The save, without how many commands were given.</summary>
    private static string Saved(ModuleSet set, CampaignRunner runner) =>
        string.Join('\n', SaveFile.ToJson(runner.State, set).Split('\n').Where(line => !line.StartsWith("  \"commands\"", StringComparison.Ordinal)));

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
        Assert.Empty(problems);
        return new CampaignRunner(set.Rules!, state!);
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, int spaces = 24, int columns = 1)
    {
        scratch.Module("cr-art", "assets");
        scratch.Module("cr-rules", "ruleset");
        scratch.Write("cr-rules/rules.json", """
            [
              { "type": "item", "id": "beam", "name": "Beam", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "size": [2, 1] },
              { "type": "item", "id": "post", "name": "Post", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "size": [1, 2] },
              { "type": "item", "id": "nails", "name": "Nails", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "stackable": true, "max_stack": 9 },
              { "type": "recipe", "id": "iron_frame", "name": "Iron Frame", "inputs": [{ "item": "iron" }], "outputs": [{ "item": "beam" }, { "item": "post" }] },
              { "type": "recipe", "id": "nails_frame", "name": "Nailed Frame", "inputs": [{ "item": "nails" }], "outputs": [{ "item": "beam" }, { "item": "post" }] },
              { "type": "attribute", "id": "smithing", "name": "Smithing", "min": 0, "max": 100, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "10" },
              { "type": "track", "id": "stamina", "name": "Stamina", "min": "0", "max": "10" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["tool"] },
              { "type": "item", "id": "iron", "name": "Iron", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1 },
              { "type": "item", "id": "hammer", "name": "Hammer", "kind": "tool", "cost": 1, "currency": "gold", "weight": 1 },
              { "type": "item", "id": "hinge_item", "name": "Hinge", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1 },
              { "type": "advancement", "id": "practice", "name": "Practice", "kind": "improvement", "improvement": { "checks": [{ "skill": "smithing", "when": "true", "amount": "1" }] } },
              { "type": "check", "id": "forge", "name": "Forge", "roll": "self.smithing", "skill": "smithing", "target": "40", "succeeds": "at-least" },
              { "type": "check", "id": "hopeless", "name": "Hopeless", "roll": "self.smithing", "skill": "smithing", "target": "400", "succeeds": "at-least" },
              {
                "type": "recipe", "id": "hinge", "name": "Hinge", "requires": "self.smithing >= 30", "requires_text": "This takes a trained smith.", "tools": ["hammer"], "check": "forge",
                "inputs": [{ "item": "iron", "count": 2 }, { "track": "stamina", "amount": "3" }], "outputs": [{ "item": "hinge_item" }]
              },
              { "type": "recipe", "id": "pair", "name": "Pair", "inputs": [{ "item": "iron", "count": 2 }], "outputs": [{ "item": "hinge_item", "count": 2 }] },
              { "type": "recipe", "id": "botch", "name": "Botch", "check": "hopeless", "inputs": [{ "item": "iron", "count": 2 }], "outputs": [{ "item": "hinge_item" }] },
              { "type": "recipe", "id": "careful_botch", "name": "Careful Botch", "check": "hopeless", "refund_on_failure": true, "inputs": [{ "item": "iron", "count": 2 }], "outputs": [{ "item": "hinge_item" }] },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 6, "track": "hp", "defeated": "self.hp <= 0", "dead": "self.hp <= 0",
                "initiative": "self.smithing", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              }
            ]
            """);
        string path = scratch.Module("cr-town", "campaign", requires: TempModules.Require("cr-rules", "^0.1.0") + ", " + TempModules.Require("cr-art", "^0.1.0"));
        scratch.Manifest("cr-town", """
            { "format": 1, "id": "cr-town", "kind": "campaign", "version": "0.1.0", "title": "Town",
              "requires": [{ "id": "cr-rules", "version": "^0.1.0" }, { "id": "cr-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/town.ts"] } }
            """);
        scratch.Write("cr-town/scripts/out/town.js", """
            const smith = "cr-town.smith";
            const job = (words, more) => ({ character: words[1], recipe: "cr-rules:hinge", ...(words.length > 2 ? { from: words.slice(2) } : {}), ...more });
            const amounts = (list) => list.map(one => `${one.id} ${one.amount}`).join(" ");
            const needs = (list, name) => list.map(one => `${one[name]} ${one.needed}/${one.have}`).join(",");
            command("hand", (words) => {
              const item = `cr-rules:${words[2]}`;
              const held = words[1] === "pack" || words[1].startsWith("floor:");
              op({ op: "apply", creature: "cr-town.hero", do: { op: "give_item", item, ...(held ? {} : { place: words[1] }) } });
              if (words[1].startsWith("floor:")) op({ op: "apply", creature: "cr-town.hero", do: { op: "transfer_item", from: "pack", to: words[1], item } });
            });
            command("work", (words) => op({ op: "craft", ...job(words) }));
            command("deliver", (words) => op({ op: "craft", character: words[1], recipe: "cr-rules:hinge", from: [words[2], "object:chest"], to: words[3] }));
            command("pair", (words) => {
              const job = { character: smith, recipe: "cr-rules:pair", to: words[2] };
              if (words[1] === "make") return op({ op: "craft", ...job });
              const plan = can_craft(job);
              say(`${plan.possible} ${plan.reason}`);
            });
            command("frame", (words) => op({ op: "craft", character: smith, recipe: `cr-rules:${words[1]}_frame`, from: ["pack"], to: words[2] ?? "pack" }));
            command("scrap", () => op({ op: "apply", creature: "cr-town.hero", do: { op: "take_item", item: "cr-rules:iron" } }));
            command("make", (words) => op({ op: "craft", character: smith, recipe: `cr-rules:${words[1]}` }));
            command("tire", (words) => op({ op: "apply", creature: words[1], do: { op: "damage", track: "cr-rules:hp", amount: "50" } }));
            command("plan", (words) => {
              const plan = can_craft(job(words));
              say(`${plan.possible} ${plan.reason} ${needs(plan.items, "item")} ${needs(plan.tracks, "track")}`);
            });
            on("craft.finished", (done) => say(`${done.character} ${done.recipe} ${done.success} spent ${amounts(done.items_spent)} ${amounts(done.tracks_spent)} made ${amounts(done.items_made)}`));
            """);
        scratch.Write("cr-town/town.json", $$"""
            [
              { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 10, "max": 10 }, "stamina": { "current": 10, "max": 10 } } }, "stats": { "smithing": 50 } },
              { "type": "character", "id": "smith", "name": "Smith", "vitals": { "tracks": { "hp": "10", "stamina": "10" } }, "stats": { "smithing": 60 }, "belongings": { "equipment": ["cr-rules:hammer"] } },
              { "type": "character", "id": "helper", "name": "Helper", "vitals": { "tracks": { "hp": "10", "stamina": "10" } }, "stats": { "smithing": 20 }, "belongings": { "equipment": ["cr-rules:hammer"] } },
              { "type": "party", "id": "crew", "name": "Crew", "position": { "area": "forge", "at": [1, 0] }, "members": [{ "character": "smith" }, { "character": "helper" }] },
              {
                "type": "area", "id": "forge", "name": "Forge", "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [{ "id": "chest", "at": [3, 0], "name": "Chest", "container": { "spaces": 4 } }, { "id": "box", "at": [2, 0], "name": "Box", "container": { "spaces": 1 } }]
              },
              { "type": "campaign", "id": "town", "name": "Town", "start": { "area": "forge", "entry": "start" }, "party": { "min": 1, "max": 3 }, "inventory": { "columns": {{columns}}, "spaces": {{spaces}} }, "starting_party": ["hero"] }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(path, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
