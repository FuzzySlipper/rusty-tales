using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Verification for #11983 (Campaign #11982):
/// canonical opaque <see cref="EntityPlace"/> handles + 1-based display fields + full per-copy
/// <c>item_state</c> across pack, equipment, object containers, floor items, actor inventories,
/// and vault storage; <c>place</c>-targeted <c>take_item</c>, <c>transfer_item</c>,
/// <c>set_item_state</c>, <c>sell_item</c>, and <c>equip</c>/<c>unequip</c>; and fixed-offer
/// shop purchases (<c>buy</c> and <c>buy_offer</c>) under <c>when</c>-guarded finite stock.
/// </summary>
public sealed class ItemPlaceAndShopOfferTests
{
    private static readonly DomainRegistry BuiltIn = TalesDomains.Default;

    private static decimal GoldTotal(CampaignRunner runner) =>
        runner.State.Party.Sum(m => m.Balances.GetValueOrDefault("gold"));

    private static List<PlayFact> Exec(CampaignRunner runner, string command) =>
        runner.Execute(command, DeterministicRandom.Shared);

    private static (string RulesDir, string CampDir) WriteWandAndShopFixture(TempModules scratch, string scriptTs)
    {
        scratch.Manifest("place-art", """
            {
              "format": 1,
              "id": "place-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Place Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        string spritePath = Path.Combine(scratch.Root, "place-art", "sprites", "smith.png");
        Directory.CreateDirectory(Path.GetDirectoryName(spritePath)!);
        File.WriteAllBytes(spritePath, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        scratch.Write("place-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "smith_sprite",
                "media": "sheet",
                "file": "sprites/smith.png",
                "frame_size": [1, 1],
                "frame_count": 1,
                "faces": "right",
                "height": 1
              }
            ]
            """);

        string rulesDir = scratch.Manifest("place-rules", """
            {
              "format": 1,
              "id": "place-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Place Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);

        scratch.Write("place-rules/rules.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "econ", "sell_fraction": 0.5 },
              { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["wand", "tool"] },
              { "type": "slot", "id": "feet", "name": "Feet", "kinds": ["boots"] },
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["might"], "method": "roll", "attribute_roll": "10" },
              { "type": "item_state", "id": "attuned", "value_type": "boolean", "initial": "false", "description": "Whether this wand is attuned." },
              { "type": "item_state", "id": "engraving", "value_type": "text", "initial": "''", "description": "Custom inscription." },
              {
                "type": "item",
                "id": "wand_of_sparks",
                "name": "Wand of Sparks",
                "kind": "wand",
                "weight": 1,
                "cost": 20,
                "currency": "gold",
                "charges": 10,
                "use": { "operations": [{ "op": "heal", "track": "hp", "amount": "1" }] },
                "state": { "attuned": "false", "engraving": "''" }
              },
              {
                "type": "item",
                "id": "wrench",
                "name": "Monkey Wrench",
                "kind": "tool",
                "weight": 1,
                "cost": 2,
                "currency": "gold"
              },
              {
                "type": "item",
                "id": "boots",
                "name": "Iron Boots",
                "kind": "boots",
                "weight": 2,
                "cost": 10,
                "currency": "gold"
              },
              {
                "type": "item",
                "id": "filler_stone",
                "name": "Pebble",
                "kind": "tool",
                "weight": 1,
                "cost": 1,
                "currency": "gold"
              }
            ]
            """);

        string campDir = scratch.Manifest("place-camp", """
            {
              "format": 1,
              "id": "place-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Place Camp",
              "requires": [
                { "id": "place-rules", "version": "^0.1.0" },
                { "id": "place-art", "version": "^0.1.0" }
              ],
              "scripts": {
                "files": ["scripts/ops.ts"],
                "state": {
                  "last_place": ""
                }
              },
              "provenance": "Test."
            }
            """);

        scratch.Write("place-camp/campaign.json", """
            [
              { "type": "variable", "id": "tools", "value_type": "number", "initial": "1" },
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "race": "place-rules:human",
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "stats": { "might": 10 },
                "progression": {
                  "creation": "place-rules:standard",
                  "levels": [{ "class": "place-rules:delver", "gain": 10 }],
                  "experience": 0
                },
                "belongings": { "balances": { "gold": 40 } }
              },
              {
                "type": "event",
                "id": "guarded_shop",
                "kind": "shop",
                "text": "Gear Shop.",
                "items": [
                  { "item": "place-rules:wrench", "stock": "tools", "when": "campaign.var.tools > 0" },
                  { "item": "place-rules:boots" }
                ]
              },
              {
                "type": "event",
                "id": "town_vault",
                "kind": "vault",
                "text": "Strongbox."
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Test Hall",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "north" } },
                "objects": [
                  { "id": "puzzle_box", "name": "Puzzle Box", "at": [1, 0], "container": { "spaces": 4 } }
                ],
                "characters": [
                  { "id": "smith", "name": "Smith", "position": { "at": [2, 1] }, "look": { "sprite": "place-art:smith_sprite" }, "services": { "talk": "guarded_shop" }, "belongings": { "pack": ["place-rules:wrench"] } }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Place Proof",
                "party": { "min": 1, "max": 4 },
                "inventory": { "shared": true, "spaces": 12 },
                "starting_party": ["ada"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        scratch.Write("place-camp/scripts/ops.ts", scriptTs);
        return (rulesDir, campDir);
    }

    private static (ModuleSet Set, CampaignRunner Runner) LoadValidatedRunner(TempModules scratch, string campDir)
    {
        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(valCode == 0, $"validate failed:\n{valOut}");

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, party, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }

    private static CampaignRunner SaveAndReload(ModuleSet set, CampaignRunner runner)
    {
        string json = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(json), "proof.save.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(reloadedState);
        return new CampaignRunner(set.Rules!, reloadedState!);
    }

    private static void SeedTwoWandsWithPackHole(CampaignRunner runner)
    {
        Definition pebble = runner.Rules.Find(DefinitionTypes.Item, "place-rules:filler_stone", out _)!;
        Definition wand = runner.Rules.Find(DefinitionTypes.Item, "place-rules:wand_of_sparks", out _)!;

        // Cell 0 = pebble (becomes a hole), cell 1 = 3-charge attuned wand, cell 2 = 27-charge unattuned wand.
        runner.State.Inventory.Put(0, ItemCopy.Default(pebble));
        runner.State.Inventory.Put(1, new ItemCopy(wand, new Dictionary<string, Value>
        {
            ["charges"] = Value.Of(3m),
            ["attuned"] = Value.Of(true),
            ["engraving"] = Value.Of("spark-A"),
        }));
        runner.State.Inventory.Put(2, new ItemCopy(wand, new Dictionary<string, Value>
        {
            ["charges"] = Value.Of(27m),
            ["attuned"] = Value.Of(false),
            ["engraving"] = Value.Of("spark-B"),
        }));

        // Create a real gap at cell 0 (before display cells 2 and 3).
        runner.State.Inventory.RemoveAt(0);
    }

    [Fact]
    public void EntityPlace_TryParse_round_trips_all_kinds_and_nested_paths()
    {
        EntityPlace[] samples =
        [
            EntityPlace.Character("tale.ada"),
            EntityPlace.StashItem("party.1", 2),
            EntityPlace.PackItem("tale.borin", 3, [0, 2]),
            EntityPlace.WornItem("tale.ada", "hand", 1),
            EntityPlace.WornItem("tale.cora", "pack_slot", 0, [1]),
            EntityPlace.VaultItem(4),
            EntityPlace.VaultItem(0, [2, 1]),
            EntityPlace.AreaObject("camp:hall", "puzzle_box"),
            EntityPlace.ObjectItem("camp:hall", "puzzle_box", 1),
            EntityPlace.ObjectItem("camp:hall", "puzzle_box", 0, [3]),
            EntityPlace.PackItem("camp.hall.smith", 0),
            EntityPlace.PackItem("camp.hall.smith", 2, [0, 1]),
            EntityPlace.FloorItem("camp:hall", 3, 5, 1),
            EntityPlace.FloorItem("camp:hall", 0, 0, 0, [2]),
            EntityPlace.Character("camp.hall.smith"),
            EntityPlace.Tile("camp:hall", 2, 4),
        ];

        foreach (EntityPlace expected in samples)
        {
            Assert.True(EntityPlace.TryParse(expected.Key, out EntityPlace? parsed), $"Failed to parse '{expected.Key}'");
            Assert.Equal(expected, parsed);
            Assert.Equal(expected.Kind, parsed!.Kind);
            Assert.Equal(expected.ContainerPath, parsed.ContainerPath);
        }

        Assert.False(EntityPlace.TryParse("", out _));
        Assert.False(EntityPlace.TryParse("unknown:0", out _));
        Assert.False(EntityPlace.TryParse("pack:hero:bad", out _));
        Assert.False(EntityPlace.TryParse("party:0", out _));
        Assert.False(EntityPlace.TryParse("pack:0:0", out _));
        Assert.False(EntityPlace.TryParse("vault:-1", out _));
    }

    [Fact]
    public void CharacterPlacesStayWithTheirOwnerAcrossReorderDismissalAndReload()
    {
        using TempModules scratch = new();
        (string rulesDir, string campDir) = WriteWandAndShopFixture(scratch, """
            command("dismiss-ada", () => { op({ op: "run_event", event: "place-camp:dismiss_ada" }); });
            command("pack-owners", () => {
              const packs = Object.keys(slice("pack").by_member).sort().join(",");
              const balances = Object.keys(slice("balances").by_member).sort().join(",");
              say(`packs=${packs}|balances=${balances}`);
            });
            """);
        string rulesPath = Path.Combine(rulesDir, "rules.json");
        var ruleDefinitions = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rulesPath))!.AsArray();
        ruleDefinitions.Add(System.Text.Json.Nodes.JsonNode.Parse("""{ "type": "condition", "id": "marked", "name": "Marked", "slot": "mark", "after_ms": 1000 }"""));
        File.WriteAllText(rulesPath, ruleDefinitions.ToJsonString());
        string campaignPath = Path.Combine(campDir, "campaign.json");
        var campaignDefinitions = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(campaignPath))!.AsArray();
        var campaign = campaignDefinitions.Single(node => node!["type"]!.GetValue<string>() == "campaign")!;
        campaign["inventory"]!["shared"] = false;
        var hall = campaignDefinitions.Single(node => node!["type"]!.GetValue<string>() == "area")!;
        hall["clock"] = new System.Text.Json.Nodes.JsonObject { ["mode"] = "real_time" };
        hall.AsObject().Remove("characters");
        campaignDefinitions.Add(System.Text.Json.Nodes.JsonNode.Parse("""{ "type": "event", "id": "dismiss_ada", "kind": "dismiss", "character": "ada" }"""));
        File.WriteAllText(campaignPath, campaignDefinitions.ToJsonString());

        (ModuleSet set, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Character first = runner.State.Party[0];
        string firstId = first.Id;
        string copyPath = Path.Combine(scratch.Root, "second.json");
        File.WriteAllText(copyPath, CharacterFile.ToJson(first));
        List<ModuleDiagnostic> problems = [];
        Character second = CharacterFile.Read(copyPath, set, problems)!;
        Assert.Empty(problems);
        second.Template = null;
        second.Name = first.Name;
        runner.State.Party.Add(second);
        string secondId = second.Id;

        Definition wand = runner.Rules.Find(DefinitionTypes.Item, "place-rules:wand_of_sparks", out _)!;
        ItemCopy firstWand = new(wand, new Dictionary<string, Value> { ["engraving"] = Value.Of("first") });
        ItemCopy secondWand = new(wand, new Dictionary<string, Value> { ["engraving"] = Value.Of("second") });
        first.Pack.Put(0, firstWand);
        second.Pack.Put(0, secondWand);
        first.Equipment.Add(firstWand);
        second.Equipment.Add(secondWand);
        string ids = string.Join(',', new[] { first.Id, second.Id }.Order(StringComparer.Ordinal));
        string owners = string.Join("\n", Exec(runner, "pack-owners").Select(fact => fact.Describe()));
        Assert.Contains($"packs={ids}|balances={ids}", owners, StringComparison.Ordinal);
        Definition marked = runner.Rules.Find(DefinitionTypes.Condition, "place-rules:marked", out _)!;
        first.ActiveConditions.Apply(marked, ConditionExpiry.SystemicGameMs(1000));
        runner.State.Domains.Find(SystemicDomain.Section)?.ClockIndex.MarkDirty();

        string firstPack = EntityPlace.PackItem(firstId, 0).Key;
        string firstWorn = EntityPlace.WornItem(firstId, "hand", 0).Key;
        string firstCharacter = EntityPlace.Character(firstId).Key;
        string stash = EntityPlace.StashItem(runner.State.Characters.Id, 0).Key;
        Assert.NotEqual(firstPack, stash);
        Assert.DoesNotContain(Exec(runner, "reorder 1 2"), fact => fact is RefusedFact);
        first.Name = "Captain Ada";
        Assert.Equal("first", StimulusEngine.Resolve(runner, firstPack)!.ItemCopy!.State["engraving"].Text);
        Assert.Equal("first", StimulusEngine.Resolve(runner, firstWorn)!.ItemCopy!.State["engraving"].Text);
        Assert.DoesNotContain(Exec(runner, "dismiss-ada"), fact => fact is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal("place-camp:hall", StimulusEngine.Resolve(runner, firstCharacter)!.AreaId); // Left where the party was.
        Assert.Contains(Exec(runner, $"drop {firstWorn}"), fact => fact is RefusedFact);
        Assert.Equal("first", StimulusEngine.Resolve(runner, firstWorn)!.ItemCopy!.State["engraving"].Text);
        Assert.Contains(Exec(runner, $"identify 1 {firstPack}"), fact => fact is RefusedFact);
        Definition vault = runner.Rules.Find(DefinitionTypes.Event, "place-camp:town_vault", out _)!;
        runner.RunEvent(vault, DeterministicRandom.Shared);
        Assert.Contains(Exec(runner, $"deposit {firstPack}"), fact => fact is RefusedFact);
        Assert.Equal("first", StimulusEngine.Resolve(runner, firstPack)!.ItemCopy!.State["engraving"].Text);
        Exec(runner, "leave");

        CampaignRunner reloaded = SaveAndReload(set, runner);
        Character savedFirst = reloaded.State.Characters.AllCharacters.Find(firstId)!;
        Assert.Null(savedFirst.Party);
        Assert.Equal("first", StimulusEngine.Resolve(reloaded, firstPack)!.ItemCopy!.State["engraving"].Text);
        Assert.Equal("first", StimulusEngine.Resolve(reloaded, firstWorn)!.ItemCopy!.State["engraving"].Text);
        Assert.Contains(marked, savedFirst.Conditions);
        Assert.DoesNotContain(marked, reloaded.State.Party[0].Conditions);
        Assert.DoesNotContain(Exec(reloaded, "wait 1s"), fact => fact is RefusedFact);
        Assert.DoesNotContain(marked, savedFirst.Conditions);
        Assert.DoesNotContain(marked, reloaded.State.Party[0].Conditions);

        Assert.True(reloaded.State.Characters.AllCharacters.Remove(savedFirst));
        Assert.Null(StimulusEngine.Resolve(reloaded, firstPack));
        Assert.Null(StimulusEngine.Resolve(reloaded, firstWorn));
        Assert.Null(StimulusEngine.Resolve(reloaded, firstCharacter));
        Character replacement = CharacterFile.Read(copyPath, set, problems)!;
        Assert.Empty(problems);
        replacement.Template = null;
        replacement.Name = "Captain Ada";
        replacement.Pack.Put(0, secondWand);
        reloaded.State.Characters.Wait(replacement, Waiting.Tavern);
        Assert.NotEqual(firstId, replacement.Id);
        Assert.Null(StimulusEngine.Resolve(reloaded, firstPack));
        Assert.Equal("second", StimulusEngine.Resolve(reloaded, EntityPlace.PackItem(replacement.Id, 0))!.ItemCopy!.State["engraving"].Text);

        // A portable copy of a deleted numbered character must not reclaim the
        // deleted owner's ID simply because its number was issued before.
        Character deletedSecond = reloaded.State.Party.Single(character => character.Id == secondId);
        File.WriteAllText(copyPath, CharacterFile.ToJson(deletedSecond));
        Assert.True(reloaded.State.Party.Remove(deletedSecond));
        Assert.True(reloaded.State.Characters.AllCharacters.Remove(deletedSecond));
        Character copiedSecond = CharacterFile.Read(copyPath, set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(secondId, copiedSecond.Id);
        reloaded.State.Party.Add(copiedSecond);
        Assert.NotEqual(secondId, copiedSecond.Id);
        Assert.Null(StimulusEngine.Resolve(reloaded, EntityPlace.PackItem(secondId, 0)));
        CampaignRunner reloadedAgain = SaveAndReload(set, reloaded);
        Assert.NotNull(reloadedAgain.State.Characters.AllCharacters.Find(copiedSecond.Id));
        Assert.Null(reloadedAgain.State.Characters.AllCharacters.Find(secondId));
    }

    [Fact]
    public void SharedStashStaysWithPartyWhileDismissedMemberKeepsWornItem()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("dismiss-ada", () => { op({ op: "run_event", event: "place-camp:dismiss_ada" }); });
            """);
        string path = Path.Combine(campDir, "campaign.json");
        var definitions = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        definitions.Add(System.Text.Json.Nodes.JsonNode.Parse("""{ "type": "event", "id": "dismiss_ada", "kind": "dismiss", "character": "ada" }"""));
        File.WriteAllText(path, definitions.ToJsonString());

        (ModuleSet set, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Character ada = runner.State.Party[0];
        string copyPath = Path.Combine(scratch.Root, "second.json");
        File.WriteAllText(copyPath, CharacterFile.ToJson(ada));
        List<ModuleDiagnostic> problems = [];
        Character second = CharacterFile.Read(copyPath, set, problems)!;
        Assert.Empty(problems);
        second.Template = null;
        second.Name = "Bryn";
        runner.State.Party.Add(second);

        Definition wand = runner.Rules.Find(DefinitionTypes.Item, "place-rules:wand_of_sparks", out _)!;
        ada.Equipment.Add(new ItemCopy(wand, new Dictionary<string, Value> { ["engraving"] = Value.Of("worn") }));
        runner.State.Inventory.Put(0, new ItemCopy(wand, new Dictionary<string, Value> { ["engraving"] = Value.Of("stash") }));
        string stash = EntityPlace.StashItem(runner.State.Characters.Id, 0).Key;
        string worn = EntityPlace.WornItem(ada.Id, "hand", 0).Key;

        Assert.DoesNotContain(Exec(runner, "reorder 1 2"), fact => fact is RefusedFact);
        Assert.DoesNotContain(Exec(runner, "dismiss-ada"), fact => fact is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        CampaignRunner reloaded = SaveAndReload(set, runner);
        Assert.Equal(stash, EntityPlace.StashItem(reloaded.State.Characters.Id, 0).Key);
        Assert.Equal("stash", StimulusEngine.Resolve(reloaded, stash)!.ItemCopy!.State["engraving"].Text);
        Assert.Equal("worn", StimulusEngine.Resolve(reloaded, worn)!.ItemCopy!.State["engraving"].Text);
        Assert.Null(reloaded.State.Characters.AllCharacters.Find(ada.Id)!.Party);
    }

    [Fact]
    public void Proof1_MultiCopySaleWithPackHole_removes_exact_copy_and_preserves_other_across_reload()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("inspect-pack", () => {
              const p = slice("pack");
              const lines = p.items.map(i => `${i.cell}|${i.place}|${i.charges}|${i.state.attuned}|${i.state.engraving}`);
              say(lines.join(";"));
            });

            command("camp-sell", (words) => {
              const targetCell = Number(words[1]);
              const p = slice("pack");
              const found = p.items.find(i => i.cell === targetCell);
              if (!found) return "no item in cell " + targetCell;
              op({ op: "apply", do: { op: "take_item", place: found.place } });
              say(`sold ${found.cell}:${found.charges}:${found.state.engraving}`);
              return undefined;
            });
            """);

        (ModuleSet set, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        SeedTwoWandsWithPackHole(runner);

        string inspected = string.Join("\n", Exec(runner, "inspect-pack").Select(f => f.Describe()));
        Assert.Contains("2|stash:party.1:1|3|true|spark-A", inspected);
        Assert.Contains("3|stash:party.1:2|27|false|spark-B", inspected);

        // Sell cell 2 (the 3-charge wand) — must remove the 3-charge wand, NOT the 27-charge wand!
        string sold = string.Join("\n", Exec(runner, "camp-sell 2").Select(f => f.Describe()));
        Assert.Contains("sold 2:3:spark-A", sold);

        CampaignRunner reloaded = SaveAndReload(set, runner);

        Assert.Null(reloaded.State.Inventory.CopyAt(0));
        Assert.Null(reloaded.State.Inventory.CopyAt(1));
        ItemCopy? survivor = reloaded.State.Inventory.CopyAt(2);
        Assert.NotNull(survivor);
        Assert.Equal(27, survivor!.Charges);
        Assert.False(survivor.State["attuned"].Boolean);
        Assert.Equal("spark-B", survivor.State["engraving"].Text);
    }

    [Fact]
    public void Proof2_PuzzleContainerRoundTrip_with_pack_hole_preserves_state_across_reload()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("stash-cell", (words) => {
              const targetCell = Number(words[1]);
              const found = items_in("pack").find(i => i.cell === targetCell);
              if (!found) return "missing cell " + targetCell;
              op({ op: "apply", do: { op: "transfer_item", place: found.place, to: "object:puzzle_box" } });
              return undefined;
            });

            command("inspect-box", () => {
              const box = items_in("object:puzzle_box");
              say(box.map(i => `${i.cell}|${i.place}|${i.charges}|${i.state.attuned}|${i.state.engraving}`).join(";"));
            });

            command("attune-in-box", () => {
              const target = items_in("object:puzzle_box")[0];
              if (!target) return "box empty";
              op({ op: "apply", do: { op: "set_item_state", place: target.place, state: "engraving", value: expr_text("recharged-in-box") } });
              op({ op: "apply", do: { op: "set_item_state", place: target.place, state: "charges", value: "item.state.charges + 5" } });
              return undefined;
            });

            command("retrieve-box", () => {
              const first = items_in("object:puzzle_box")[0];
              if (!first) return "box empty";
              op({ op: "apply", do: { op: "transfer_item", place: first.place, to: "pack" } });
              return undefined;
            });
            """);

        (ModuleSet set, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        SeedTwoWandsWithPackHole(runner);

        // Move the 3-charge wand (display cell 2, after hole at cell 1) into puzzle_box.
        Exec(runner, "stash-cell 2");
        Assert.Null(runner.State.Inventory.CopyAt(1));
        Assert.Equal(27, runner.State.Inventory.CopyAt(2)!.Charges);

        CampaignRunner reloaded = SaveAndReload(set, runner);

        string inBox = string.Join("\n", Exec(reloaded, "inspect-box").Select(f => f.Describe()));
        Assert.Contains("1|objitem:place-camp:hall@puzzle_box:0|3|true|spark-A", inBox);

        // Mutate per-copy item_state directly inside the container by place, then move it back to pack.
        Exec(reloaded, "attune-in-box");
        Exec(reloaded, "retrieve-box");

        string boxAfter = string.Join("\n", Exec(reloaded, "inspect-box").Select(f => f.Describe()));
        Assert.DoesNotContain("objitem:", boxAfter);

        ItemCopy? retrieved = reloaded.State.Inventory.Copies.FirstOrDefault(c => c.State["engraving"].Text == "recharged-in-box");
        Assert.NotNull(retrieved);
        Assert.Equal(8, retrieved!.Charges);
        Assert.True(retrieved.State["attuned"].Boolean);
        Assert.Equal(27, reloaded.State.Inventory.CopyAt(2)!.Charges);
    }

    [Fact]
    public void Proof3_ShopBuy_and_BuyOffer_keep_selected_offer_fixed_when_when_guard_drops_after_stock_depletes()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            project("open_shop_offers", () => shop_offers());

            command("open-shop", () => {
              op({ op: "run_event", event: "place-camp:guarded_shop" });
            });

            command("open-and-buy-offer", (words) => {
              const handle = words[1] ?? "";
              op({ op: "run_event", event: "place-camp:guarded_shop" });
              op({ op: "buy_offer", offer: handle, quantity: 2 });
            });
            """);

        // 3a: Stock CLI `buy 1 2` must buy 1 wrench, report sold out, leave 38 gold, and NOT buy boots.
        string wrenchOfferHandle;
        {
            (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
            Exec(runner, "open-shop");
            ScriptViewFact view = Assert.Single(Exec(runner, "view open_shop_offers").OfType<ScriptViewFact>());
            wrenchOfferHandle = view.Data.GetProperty("stock")[0].GetProperty("offer").GetString()!;
            Assert.Equal("shop:place-camp:guarded_shop:0", wrenchOfferHandle);

            List<PlayFact> buyFacts = Exec(runner, "buy 1 2");
            string text = string.Join("\n", buyFacts.Select(f => f.Describe()));

            Assert.Contains("sold out", text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(38m, GoldTotal(runner));
            Assert.Single(runner.State.Inventory.Copies, c => c.Item.Id == "wrench");
            Assert.DoesNotContain(runner.State.Inventory.Copies, c => c.Item.Id == "boots");
        }

        // 3b: Script `buy_offer` with quantity: 2 using the handle read from `shop_offers()` must behave identically and never shift to boots.
        {
            (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
            List<PlayFact> opFacts = Exec(runner, $"open-and-buy-offer {wrenchOfferHandle}");
            string text = string.Join("\n", opFacts.Select(f => f.Describe()));

            Assert.Contains("sold out", text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(38m, GoldTotal(runner));
            Assert.Single(runner.State.Inventory.Copies, c => c.Item.Id == "wrench");
            Assert.DoesNotContain(runner.State.Inventory.Copies, c => c.Item.Id == "boots");
        }
    }

    [Fact]
    public void Proof4_ShopOffers_Vault_and_ActorInventory_address_copies_by_place_and_offer_handle()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            project("open_shop_offers", () => {
              const offers = shop_offers();
              if (!offers) return null;
              return {
                shop: offers.shop,
                stock: offers.stock,
                carried: offers.carried.map(c => {
                  const copy = item_at(c.place);
                  return {
                    place: c.place,
                    engraving: copy ? copy.state.engraving : null,
                  };
                }),
              };
            });

            command("open-shop", () => {
              op({ op: "run_event", event: "place-camp:guarded_shop" });
            });

            command("open-and-sell-place", (words) => {
              const place = words[1] ?? "";
              op({ op: "run_event", event: "place-camp:guarded_shop" });
              op({ op: "sell_item", place });
            });

            command("vault-roundtrip", () => {
              const wand = items_in("pack").find(i => i.state.engraving === "spark-B");
              if (!wand) return "no spark-B";
              op({ op: "apply", do: { op: "transfer_item", place: wand.place, to: "vault" } });
              return undefined;
            });

            command("vault-back", () => {
              const first = items_in("vault")[0];
              if (!first) return "vault empty";
              say(`vault:${first.cell}|${first.place}|${first.charges}|${first.state.engraving}`);
              op({ op: "apply", do: { op: "transfer_item", place: first.place, to: "pack" } });
              return undefined;
            });

            command("actor-roundtrip", () => {
              const first = items_in("character:place-camp.hall.smith")[0];
              if (!first) return "smith empty";
              say(`smith:${first.cell}|${first.place}|${first.id}`);
              op({ op: "apply", do: { op: "transfer_item", place: first.place, to: "pack", policy: "ignore_owner" } });
              return undefined;
            });
            """);

        (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        SeedTwoWandsWithPackHole(runner);

        // Open shop, read `shop_offers()` + `item_at(c.place)` from TS view, then sell exact wand copy (`spark-A`, 3 charges) via `sell_item` by `place`.
        Exec(runner, "open-shop");
        ScriptViewFact shopView = Assert.Single(Exec(runner, "view open_shop_offers").OfType<ScriptViewFact>());
        string sparkAPlace = shopView.Data.GetProperty("carried").EnumerateArray()
            .Single(c => c.GetProperty("engraving").GetString() == "spark-A")
            .GetProperty("place").GetString()!;
        Assert.Equal("stash:party.1:1", sparkAPlace);
        Exec(runner, "leave");

        Exec(runner, $"open-and-sell-place {sparkAPlace}");
        Exec(runner, "leave");
        Assert.Single(runner.State.Inventory.Copies, c => c.Item.Id == "wand_of_sparks");
        Assert.Equal("spark-B", runner.State.Inventory.Copies.Single(c => c.Item.Id == "wand_of_sparks").State["engraving"].Text);
        Assert.Equal(50m, GoldTotal(runner)); // 40 + 0.5 * 20

        // Vault round-trip by place (`stash:party.1:2` -> `vault:0` -> back to pack).
        Exec(runner, "vault-roundtrip");
        Assert.Empty(runner.State.Inventory.Copies);
        string vaultOut = string.Join("\n", Exec(runner, "vault-back").Select(f => f.Describe()));
        Assert.Contains("vault:1|vault:0|27|spark-B", vaultOut);
        Assert.Single(runner.State.Inventory.Copies, c => c.Charges == 27 && c.State["engraving"].Text == "spark-B");

        // Actor inventory inspect & transfer by place.
        string actorOut = string.Join("\n", Exec(runner, "actor-roundtrip").Select(f => f.Describe()));
        Assert.Contains("smith:1|pack:place-camp.hall.smith:0|place-rules:wrench", actorOut);
        Assert.Contains(runner.State.Inventory.Copies, c => c.Item.Id == "wrench");
    }

    [Fact]
    public void Review_R11983_1_NestedContainers_VaultCommands_and_SystemicTakeFromContainer_accept_EntityPlace()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("inspect-nested", (words) => {
              const bagPlace = words[1] ?? "";
              const inside = items_in("inside:" + bagPlace);
              const direct = items_in(bagPlace);
              say(`inside=${inside.map(i => `${i.cell}|${i.place}|${i.state.engraving}`).join(",")};direct=${direct.length}`);
            });

            command("mark-nested", (words) => {
              const targetPlace = words[1] ?? "";
              op({ op: "apply", do: { op: "set_item_state", place: targetPlace, state: "engraving", value: expr_text("nested-edited") } });
            });

            command("open-vault", () => {
              op({ op: "run_event", event: "place-camp:town_vault" });
            });

            command("find-wand-place", () => {
              const found = items_in("pack").find(i => i.id === "place-rules:wand_of_sparks");
              say("wand_place=" + (found ? found.place : "none"));
            });
            """);

        // Add a container item (satchel) and systemic interaction using `take_from_container` with explicit `place`!
        string rulesPath = Path.Combine(scratch.Root, "place-rules", "rules.json");
        string rulesJson = File.ReadAllText(rulesPath);
        int lastBracket = rulesJson.LastIndexOf(']');
        rulesJson = rulesJson[..lastBracket] + """
              ,
              {
                "type": "item",
                "id": "satchel",
                "name": "Satchel",
                "kind": "tool",
                "weight": 1,
                "cost": 5,
                "currency": "gold",
                "container": { "spaces": 4 }
              },
              {
                "type": "interaction",
                "id": "pluck_second",
                "verbs": ["pluck"],
                "target": { "kind": "object", "id": "puzzle_box" },
                "operations": [
                  { "op": "take_from_container", "place": "objitem:place-camp:hall@puzzle_box:1" }
                ]
              }
            ]
            """;
        File.WriteAllText(rulesPath, rulesJson);

        (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Definition satchelDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:satchel", out _)!;
        Definition wandDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:wand_of_sparks", out _)!;

        runner.State.Inventory.Put(0, ItemCopy.Default(satchelDef));
        runner.State.Inventory.Put(1, new ItemCopy(wandDef, new Dictionary<string, Value>
        {
            ["charges"] = Value.Of(4m),
            ["attuned"] = Value.Of(false),
            ["engraving"] = Value.Of("bag-A"),
        }));
        runner.State.Inventory.Put(2, new ItemCopy(wandDef, new Dictionary<string, Value>
        {
            ["charges"] = Value.Of(9m),
            ["attuned"] = Value.Of(true),
            ["engraving"] = Value.Of("bag-B"),
        }));

        // Stow both wands into satchel using opaque EntityPlace handles!
        Assert.DoesNotContain(Exec(runner, "stow stash:party.1:1 stash:party.1:0"), f => f is RefusedFact);
        Assert.DoesNotContain(Exec(runner, "stow stash:party.1:2 stash:party.1:0"), f => f is RefusedFact);

        // Read nested copies via items_in("inside:<bag_place>") and direct items_in(<bag_place>).
        string nestedOut = string.Join("\n", Exec(runner, "inspect-nested stash:party.1:0").Select(f => f.Describe()));
        Assert.Contains("inside=1|stash:party.1:0/0|bag-A,2|stash:party.1:0/1|bag-B;direct=2", nestedOut);

        // Mutate the second nested copy directly by nested EntityPlace, then unpack it by nested EntityPlace.
        Exec(runner, "mark-nested stash:party.1:0/1");
        Assert.DoesNotContain(Exec(runner, "unpack stash:party.1:0/1"), f => f is RefusedFact);

        ItemCopy? unpacked = runner.State.Inventory.Copies.FirstOrDefault(c => c.Item == wandDef);
        Assert.NotNull(unpacked);
        Assert.Equal("nested-edited", unpacked!.State["engraving"].Text);
        Assert.Equal(9, unpacked.Charges);

        // Deposit and withdraw in open vault using opaque EntityPlace handles.
        string findOut = string.Join("\n", Exec(runner, "find-wand-place").Select(f => f.Describe()));
        string wandPlace = findOut.Split("wand_place=")[1].Trim();
        Exec(runner, "open-vault");
        Assert.DoesNotContain(Exec(runner, $"deposit {wandPlace}"), f => f is RefusedFact);
        Assert.DoesNotContain(runner.State.Inventory.Copies, c => c.Item == wandDef);
        Assert.DoesNotContain(Exec(runner, "withdraw vault:0"), f => f is RefusedFact);
        Assert.Contains(runner.State.Inventory.Copies, c => c.Item == wandDef && c.State["engraving"].Text == "nested-edited");
        Exec(runner, "leave");

        // Systemic interaction `take_from_container` with explicit `place` removes exact addressed copy.
        var box = runner.AreaObjects.ContainerOf(runner.State.Area, "puzzle_box")!;
        box.Value.Contents.Add(new ItemCopy(wandDef, new Dictionary<string, Value> { ["charges"] = Value.Of(1m), ["attuned"] = Value.Of(false), ["engraving"] = Value.Of("keep-me") }));
        box.Value.Contents.Add(new ItemCopy(wandDef, new Dictionary<string, Value> { ["charges"] = Value.Of(2m), ["attuned"] = Value.Of(true), ["engraving"] = Value.Of("take-me") }));
        Assert.DoesNotContain(Exec(runner, "pluck puzzle_box"), f => f is RefusedFact);
        Assert.Single(box.Value.Contents);
        Assert.Equal("keep-me", box.Value.Contents[0].State["engraving"].Text);
    }

    [Fact]
    public void Review_R11983_2_PartyItems_ShopCarriedState_and_GappedVaultWithdrawSlots_expose_full_display_and_state()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            project("check_reads", { reads: ["vault"] }, (_state, reads) => ({
              party: party().members.map(m => ({ items: m.belongings.equipment })),
              vault_items: items_in("vault"),
              vault_slice: reads.vault,
              shop: shop_offers(),
            }));

            command("open-vault", () => op({ op: "run_event", event: "place-camp:town_vault" }));
            command("open-shop", () => op({ op: "run_event", event: "place-camp:guarded_shop" }));
            """);

        // Add a multi-position finger slot (count: 2) and ring item to rules.json.
        string rulesPath = Path.Combine(scratch.Root, "place-rules", "rules.json");
        string rulesJson = File.ReadAllText(rulesPath);
        int lastBracket = rulesJson.LastIndexOf(']');
        rulesJson = rulesJson[..lastBracket] + """
              ,
              { "type": "slot", "id": "finger", "name": "Finger", "kinds": ["ring"], "count": 2 },
              {
                "type": "item",
                "id": "signet",
                "name": "Signet Ring",
                "kind": "ring",
                "weight": 0.1,
                "cost": 15,
                "currency": "gold",
                "state": { "attuned": "false", "engraving": "''" }
              }
            ]
            """;
        File.WriteAllText(rulesPath, rulesJson);

        (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Definition ringDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:signet", out _)!;
        Definition wandDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:wand_of_sparks", out _)!;
        Character ada = runner.State.Party[0];

        ada.Equipment.Add(new ItemCopy(ringDef, new Dictionary<string, Value> { ["attuned"] = Value.Of(true), ["engraving"] = Value.Of("left-hand") }));
        ada.Equipment.Add(new ItemCopy(ringDef, new Dictionary<string, Value> { ["attuned"] = Value.Of(false), ["engraving"] = Value.Of("right-hand") }));

        // Seed pack with a wand carrying full state for shop_offers().carried.
        runner.State.Inventory.Put(1, new ItemCopy(wandDef, new Dictionary<string, Value>
        {
            ["charges"] = Value.Of(6m),
            ["attuned"] = Value.Of(true),
            ["engraving"] = Value.Of("shop-wand"),
        }));

        // Seed vault with two items and remove index 0 to leave a real gap at cell 0, survivor at cell 1!
        VaultState vault = VaultDomain.StateOf(runner.State.Domains);
        vault.Stored.Put(0, ItemCopy.Default(ringDef));
        vault.Stored.Put(1, new ItemCopy(wandDef, new Dictionary<string, Value>
        {
            ["charges"] = Value.Of(12m),
            ["attuned"] = Value.Of(true),
            ["engraving"] = Value.Of("vault-survivor"),
        }));
        vault.Stored.RemoveAt(0);

        Exec(runner, "open-vault");
        ScriptViewFact vaultView = Assert.Single(Exec(runner, "view check_reads").OfType<ScriptViewFact>());

        // belongings.equipment includes member, slot, slot_position (1 and 2), convenience fields, and full state.
        var wornItems = vaultView.Data.GetProperty("party")[0].GetProperty("items");
        Assert.Equal(2, wornItems.GetArrayLength());
        Assert.Equal("Ada", wornItems[0].GetProperty("member").GetString());
        Assert.Equal(1, wornItems[0].GetProperty("slot_position").GetInt32());
        Assert.Equal("left-hand", wornItems[0].GetProperty("state").GetProperty("engraving").GetString());
        Assert.Equal(2, wornItems[1].GetProperty("slot_position").GetInt32());
        Assert.Equal("right-hand", wornItems[1].GetProperty("state").GetProperty("engraving").GetString());

        // Gapped vault: items_in("vault")[0].cell MUST be 1 (matching compact `withdraw 1`), while place is `vault:1`.
        var vaultItem = vaultView.Data.GetProperty("vault_items")[0];
        Assert.Equal(1, vaultItem.GetProperty("cell").GetInt32());
        Assert.Equal("vault:1", vaultItem.GetProperty("place").GetString());
        Assert.Equal("vault-survivor", vaultItem.GetProperty("state").GetProperty("engraving").GetString());

        // Vault slice exposes full per-copy `state` too!
        var vaultSliceStored = vaultView.Data.GetProperty("vault_slice").GetProperty("stored")[0];
        Assert.Equal(1, vaultSliceStored.GetProperty("number").GetInt32());
        Assert.Equal("vault:1", vaultSliceStored.GetProperty("item_place").GetString());
        Assert.Equal("vault-survivor", vaultSliceStored.GetProperty("state").GetProperty("engraving").GetString());

        // `withdraw 1` succeeds using the cell reported by `items_in("vault")[0].cell`!
        Assert.DoesNotContain(Exec(runner, "withdraw 1"), f => f is RefusedFact);
        Assert.Contains(runner.State.Inventory.Copies, c => c.State.TryGetValue("engraving", out Value v) && v.Text == "vault-survivor");
        Exec(runner, "leave");

        // Shop carried offers expose full `state` directly on `shop_offers().carried` without extra lookups.
        Exec(runner, "open-shop");
        ScriptViewFact shopView = Assert.Single(Exec(runner, "view check_reads").OfType<ScriptViewFact>());
        var carried = shopView.Data.GetProperty("shop").GetProperty("carried").EnumerateArray().ToList();
        var shopWand = Assert.Single(carried, c => c.GetProperty("state").TryGetProperty("engraving", out var e) && e.GetString() == "shop-wand");
        Assert.Equal(2, shopWand.GetProperty("cell").GetInt32());
        Assert.True(shopWand.GetProperty("state").GetProperty("attuned").GetBoolean());
        Exec(runner, "leave");
    }

    [Fact]
    public void Review_R11983_3_SetItemState_on_multi_count_floor_stack_splits_edited_copy_from_untouched_sibling()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("edit-floor", () => {
              const first = items_in("floor:1,1")[0];
              if (!first) return "nothing on floor";
              op({ op: "apply", do: { op: "set_item_state", place: first.place, state: "engraving", value: expr_text("floor-marked") } });
              op({ op: "apply", do: { op: "set_item_state", place: first.place, state: "charges", value: "7" } });
              return undefined;
            });
            """);

        (ModuleSet set, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Definition wandDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:wand_of_sparks", out _)!;

        // Place a stack of 2 identical wands on floor (1, 1).
        runner.State.Features.FloorItems.Add(new FloorItem
        {
            Area = runner.State.Area,
            X = 1,
            Y = 1,
            Copy = ItemCopy.Default(wandDef),
            Count = 2,
        });

        Exec(runner, "edit-floor");

        // Must split cleanly into 2 floor entries: one edited (Count=1, charges=7, engraving="floor-marked") and one untouched (Count=1, charges=10, engraving="").
        CampaignRunner reloaded = SaveAndReload(set, runner);
        Assert.Equal(2, reloaded.State.Features.FloorItems.Count);
        Assert.All(reloaded.State.Features.FloorItems, fi => Assert.Equal(1, fi.Count));
        Assert.Single(reloaded.State.Features.FloorItems, fi => fi.Copy.Charges == 7 && fi.Copy.State["engraving"].Text == "floor-marked");
        Assert.Single(reloaded.State.Features.FloorItems, fi => fi.Copy.Charges == 10 && fi.Copy.State["engraving"].Text == "");
    }

    [Fact]
    public void Review_R11983_4_Explicit_place_miss_in_set_item_state_and_enchant_item_never_falls_back_to_ambient_item()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, "");

        // Add a wand whose `use` tries to `set_item_state` on a non-existent `place`, and a spell whose `enchant_item` targets a non-existent `place`.
        string rulesPath = Path.Combine(scratch.Root, "place-rules", "rules.json");
        string rulesJson = File.ReadAllText(rulesPath);
        int lastBracket = rulesJson.LastIndexOf(']');
        rulesJson = rulesJson[..lastBracket] + """
              ,
              {
                "type": "item",
                "id": "probe_wand",
                "name": "Probe Wand",
                "kind": "wand",
                "weight": 1,
                "cost": 10,
                "currency": "gold",
                "charges": 5,
                "state": { "attuned": "false", "engraving": "'intact'" },
                "use": {
                  "operations": [
                    { "op": "set_item_state", "place": "stash:party.1:99", "state": "engraving", "value": "'corrupted'" }
                  ]
                }
              },
              {
                "type": "spell",
                "id": "bad_enchant",
                "name": "Bad Enchant",
                "lists": { "delver": 1 },
                "range": "touch",
                "duration": "instant",
                "area": "1 item",
                "casting_time": "1",
                "field": {
                  "target": "item",
                  "operations": [
                    { "op": "enchant_item", "place": "stash:party.1:99", "charges_delta": "5" }
                  ]
                },
                "description": "Tries to enchant an explicit missing place."
              }
            ]
            """;
        File.WriteAllText(rulesPath, rulesJson);

        (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Definition probeDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:probe_wand", out _)!;
        Definition spellDef = runner.Rules.Find(DefinitionTypes.Spell, "place-rules:bad_enchant", out _)!;
        runner.State.Inventory.Put(0, ItemCopy.Default(probeDef));
        runner.State.Party[0].Spells.Add(spellDef);

        // Using probe_wand consumes 1 charge (5 -> 4), and must NOT mutate probe_wand's engraving when explicit `place: "stash:party.1:99"` misses.
        List<PlayFact> useFacts = Exec(runner, "use 1 1");
        Assert.Contains(useFacts, f => f is RefusedFact);
        Assert.Equal("intact", runner.State.Inventory.CopyAt(0)!.State["engraving"].Text);
        int chargesAfterUse = runner.State.Inventory.CopyAt(0)!.Charges!.Value;

        // Casting bad_enchant targeting the carried wand must NOT mutate the targeted wand's charges when explicit `place: "stash:party.1:99"` misses.
        List<PlayFact> castFacts = Exec(runner, "cast 1 bad_enchant 1");
        Assert.Contains(castFacts, f => f is RefusedFact);
        Assert.Equal(chargesAfterUse, runner.State.Inventory.CopyAt(0)!.Charges);
    }

    [Fact]
    public void Review_R11983_5_Transfer_and_TakeItem_by_floor_place_sync_weighted_pressure_plates()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("drop-boots", () => {
              const boots = items_in("pack").find(i => i.id === "place-rules:boots");
              if (!boots) return "no boots";
              op({ op: "apply", do: { op: "transfer_item", place: boots.place, to: "floor:1,0" } });
              return undefined;
            });

            command("consume-plate", () => {
              const first = items_in("floor:1,0")[0];
              if (!first) return "empty";
              op({ op: "apply", do: { op: "take_item", place: first.place } });
              return undefined;
            });

            command("lift-plate", () => {
              const first = items_in("floor:1,0")[0];
              if (!first) return "empty";
              op({ op: "apply", do: { op: "transfer_item", place: first.place, to: "pack" } });
              return undefined;
            });
            """);

        // Add `plate_pressed` boolean variable and weighted trigger on (1, 0) in hall.
        string campPath = Path.Combine(scratch.Root, "place-camp", "campaign.json");
        string campJson = File.ReadAllText(campPath)
            .Replace(
                """{ "type": "variable", "id": "tools", "value_type": "number", "initial": "1" },""",
                """{ "type": "variable", "id": "tools", "value_type": "number", "initial": "1" }, { "type": "variable", "id": "plate_pressed", "value_type": "boolean", "initial": "false" },""")
            .Replace(
                "\"entries\": { \"start\": { \"at\": [1, 1], \"facing\": \"north\" } },",
                "\"entries\": { \"start\": { \"at\": [1, 1], \"facing\": \"north\" } }, \"triggers\": [{ \"id\": \"plate_1\", \"at\": [1, 0], \"weight_triggered\": true, \"set\": { \"plate_pressed\": \"true\" }, \"on_release\": { \"set\": { \"plate_pressed\": \"false\" } } }],");
        File.WriteAllText(campPath, campJson);

        (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Definition bootsDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:boots", out _)!;
        runner.State.Inventory.Put(0, ItemCopy.Default(bootsDef));
        runner.State.Inventory.Put(1, ItemCopy.Default(bootsDef));

        bool IsPressed() => runner.State.Variables["plate_pressed"].Boolean;
        Assert.False(IsPressed());

        // Transfer onto floor:1,0 depresses the weighted plate.
        Exec(runner, "drop-boots");
        Assert.True(IsPressed());

        // take_item by floor place removes the item and releases the weighted plate.
        Exec(runner, "consume-plate");
        Assert.False(IsPressed());

        // Transfer second pair onto floor:1,0 depresses again; transfer_item by floor place back to pack releases it.
        Exec(runner, "drop-boots");
        Assert.True(IsPressed());
        Exec(runner, "lift-plate");
        Assert.False(IsPressed());
    }

    [Fact]
    public void Review_R11983_6_A_pickpocket_spell_and_a_place_take_from_one_pack()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("steal-by-place", () => {
              const first = items_in("character:place-camp.hall.smith")[0];
              if (!first) return "empty";
              op({ op: "apply", do: { op: "transfer_item", place: first.place, to: "pack", policy: "ignore_owner" } });
              return undefined;
            });

            command("smith-count", () => say("smith=" + items_in("character:place-camp.hall.smith").length));
            """);

        string rulesPath = Path.Combine(scratch.Root, "place-rules", "rules.json");
        string rulesJson = File.ReadAllText(rulesPath);
        int lastBracket = rulesJson.LastIndexOf(']');
        rulesJson = rulesJson[..lastBracket] + """
              ,
              {
                "type": "spell",
                "id": "filch",
                "name": "Filch",
                "lists": { "delver": 1 },
                "range": "3",
                "duration": "instant",
                "area": "1 actor",
                "casting_time": "1",
                "field": {
                  "target": "character",
                  "range": "3",
                  "operations": [
                    { "op": "transfer_item", "from": "target", "to": "pack", "policy": "ignore_owner" }
                  ]
                },
                "description": "Lifts an item from an actor."
              }
            ]
            """;
        File.WriteAllText(rulesPath, rulesJson);

        // Direction 1: steal by place first -> legacy spell sees empty inventory (no duplicate wrench!).
        {
            (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
            runner.State.Party[0].Spells.Add(runner.Rules.Find(DefinitionTypes.Spell, "place-rules:filch", out _)!);
            Exec(runner, "steal-by-place");
            Assert.Single(runner.State.Inventory.Copies, c => c.Item.Id == "wrench");

            Exec(runner, "cast 1 filch smith");
            Assert.Single(runner.State.Inventory.Copies, c => c.Item.Id == "wrench");
        }

        // Direction 2: legacy spell first -> items_in("character:place-camp.hall.smith") sees empty inventory!
        {
            (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
            runner.State.Party[0].Spells.Add(runner.Rules.Find(DefinitionTypes.Spell, "place-rules:filch", out _)!);
            Exec(runner, "cast 1 filch smith");
            Assert.Single(runner.State.Inventory.Copies, c => c.Item.Id == "wrench");

            string countOut = string.Join("\n", Exec(runner, "smith-count").Select(f => f.Describe()));
            Assert.Contains("smith=0", countOut);
        }
    }

    [Fact]
    public void Review_R11983_7_Combat_action_transfer_item_rejects_place_cleanly_at_validation()
    {
        using TempModules scratch = new();
        scratch.Manifest("combat-place-rules", """
            {
              "format": 1,
              "id": "combat-place-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Combat Place Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write("combat-place-rules/rules.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              {
                "type": "action",
                "id": "bad_steal",
                "name": "Bad Steal",
                "target": "enemy",
                "operations": [
                  { "op": "transfer_item", "place": "stash:party.1:0", "to": "pack" }
                ]
              }
            ]
            """);

        (int code, string output) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "combat-place-rules"));
        Assert.NotEqual(0, code);
        Assert.Contains("place", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("combat", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Review_R11983_8_Transfer_to_member_pack_honors_multi_cell_footprint_and_weight_limit()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("pull-to-ada", () => {
              const first = items_in("object:puzzle_box")[0];
              if (!first) return "empty";
              op({ op: "apply", do: { op: "transfer_item", place: first.place, to: "pack:1" } });
              return undefined;
            });
            """);

        // Add a 2x1 greatsword and a heavy 6-weight anvil to rules.json, and switch campaign inventory to per-member 2x2 grid with max_weight 5.
        string rulesPath = Path.Combine(scratch.Root, "place-rules", "rules.json");
        string rulesJson = File.ReadAllText(rulesPath);
        int lastBracket = rulesJson.LastIndexOf(']');
        rulesJson = rulesJson[..lastBracket] + """
              ,
              { "type": "item", "id": "greatsword", "name": "Greatsword", "kind": "tool", "weight": 2, "size": [2, 1], "cost": 10, "currency": "gold" },
              { "type": "item", "id": "anvil", "name": "Iron Anvil", "kind": "tool", "weight": 6, "size": [1, 1], "cost": 10, "currency": "gold" }
            ]
            """;
        File.WriteAllText(rulesPath, rulesJson);

        string campPath = Path.Combine(scratch.Root, "place-camp", "campaign.json");
        string campJson = File.ReadAllText(campPath).Replace(
            "\"inventory\": { \"shared\": true, \"spaces\": 12 },",
            "\"inventory\": { \"shared\": false, \"spaces\": 4, \"columns\": 2, \"max_weight\": \"5\" },");
        File.WriteAllText(campPath, campJson);

        (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Definition swordDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:greatsword", out _)!;
        Definition anvilDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:anvil", out _)!;
        Character ada = runner.State.Party[0];

        // Put one 2x1 greatsword at cell 0 (occupying cells 0 and 1).
        ada.Pack.Put(0, ItemCopy.Default(swordDef));

        // Put two more greatswords in puzzle_box.
        var box = runner.AreaObjects.ContainerOf(runner.State.Area, "puzzle_box")!;
        box.Value.Contents.Add(ItemCopy.Default(swordDef));
        box.Value.Contents.Add(ItemCopy.Default(swordDef));

        // First transfer fits in row 2 (cell 2, NOT cell 1!).
        Assert.DoesNotContain(Exec(runner, "pull-to-ada"), f => f is RefusedFact);
        Assert.NotNull(ada.Pack.CopyAt(0));
        Assert.Null(ada.Pack.CopyAt(1));
        Assert.NotNull(ada.Pack.CopyAt(2));
        Assert.Single(box.Value.Contents);

        // Second transfer has no fitting 2x1 rect -> refused cleanly, source stays in puzzle_box!
        Assert.Contains(Exec(runner, "pull-to-ada"), f => f is RefusedFact);
        Assert.Single(box.Value.Contents);

        // Clear Ada's pack and test overweight item (6 > weight_limit 5) -> refused cleanly, anvil stays in puzzle_box!
        ada.Pack.Put(0, (ItemCopy?)null);
        ada.Pack.Put(2, (ItemCopy?)null);
        box.Value.Contents.Clear();
        box.Value.Contents.Add(ItemCopy.Default(anvilDef));
        Assert.Contains(Exec(runner, "pull-to-ada"), f => f is RefusedFact);
        Assert.Single(box.Value.Contents);
    }

    [Fact]
    public void Review_R11983_9_Direct_floor_container_place_in_items_in_enumerates_contents()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("inspect-floor-satchel", () => {
              const onFloor = items_in("floor:1,1");
              const satchel = onFloor.find(i => i.id === "place-rules:satchel");
              if (!satchel) return "no satchel on floor";
              const insideDirect = items_in(satchel.place);
              const insidePrefix = items_in("inside:" + satchel.place);
              say(`direct=${insideDirect.map(i => `${i.place}|${i.state.engraving}`).join(",")};prefix=${insidePrefix.length}`);
              return undefined;
            });
            """);

        string rulesPath = Path.Combine(scratch.Root, "place-rules", "rules.json");
        string rulesJson = File.ReadAllText(rulesPath);
        int lastBracket = rulesJson.LastIndexOf(']');
        rulesJson = rulesJson[..lastBracket] + """
              ,
              { "type": "item", "id": "satchel", "name": "Satchel", "kind": "tool", "weight": 1, "cost": 5, "currency": "gold", "container": { "spaces": 4 } }
            ]
            """;
        File.WriteAllText(rulesPath, rulesJson);

        (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Definition satchelDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:satchel", out _)!;
        Definition wandDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:wand_of_sparks", out _)!;
        ItemCopy wand = new(wandDef, new Dictionary<string, Value> { ["charges"] = Value.Of(5m), ["attuned"] = Value.Of(true), ["engraving"] = Value.Of("floor-bag-wand") });
        ItemCopy satchel = ItemCopy.Default(satchelDef).PutInContainer(0, wand);
        runner.State.Features.FloorItems.Add(new FloorItem { Area = runner.State.Area, X = 1, Y = 1, Copy = satchel, Count = 1 });

        string output = string.Join("\n", Exec(runner, "inspect-floor-satchel").Select(f => f.Describe()));
        Assert.Contains("direct=floor:place-camp:hall@1,1:0/0|floor-bag-wand;prefix=1", output);
    }

    [Fact]
    public void Review_R11983_10_ShopCarried_and_ItemAt_use_EquipmentSlots_slot_and_position()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            project("worn_check", () => {
              const p = party().members[0]?.belongings.equipment ?? [];
              const at = p.map(e => item_at(e.place));
              const shop = shop_offers();
              return { party_items: p, item_at_items: at, shop_carried: shop ? shop.carried : [] };
            });
            command("open-shop", () => op({ op: "run_event", event: "place-camp:guarded_shop" }));
            """);

        string rulesPath = Path.Combine(scratch.Root, "place-rules", "rules.json");
        string rulesJson = File.ReadAllText(rulesPath);
        int lastBracket = rulesJson.LastIndexOf(']');
        rulesJson = rulesJson[..lastBracket] + """
              ,
              { "type": "slot", "id": "finger", "name": "Finger", "kinds": ["ring"], "count": 2 },
              { "type": "slot", "id": "left_ear", "name": "Left Ear", "kinds": ["earring"] },
              { "type": "slot", "id": "right_ear", "name": "Right Ear", "kinds": ["earring"] },
              { "type": "item", "id": "signet", "name": "Signet Ring", "kind": "ring", "weight": 0.1, "cost": 10, "currency": "gold" },
              { "type": "item", "id": "stud", "name": "Silver Stud", "kind": "earring", "weight": 0.1, "cost": 8, "currency": "gold" }
            ]
            """;
        File.WriteAllText(rulesPath, rulesJson);

        (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Definition ringDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:signet", out _)!;
        Definition studDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:stud", out _)!;
        Character ada = runner.State.Party[0];
        ada.Equipment.Add(ItemCopy.Default(ringDef));
        ada.Equipment.Add(ItemCopy.Default(ringDef));
        ada.Equipment.Add(ItemCopy.Default(studDef));
        ada.Equipment.Add(ItemCopy.Default(studDef));

        Exec(runner, "open-shop");
        ScriptViewFact view = Assert.Single(Exec(runner, "view worn_check").OfType<ScriptViewFact>());

        (string Slot, int Pos)[] expected = [("finger", 1), ("finger", 2), ("left_ear", 1), ("right_ear", 1)];
        foreach (string listName in new[] { "party_items", "item_at_items", "shop_carried" })
        {
            var arr = view.Data.GetProperty(listName);
            Assert.Equal(4, arr.GetArrayLength());
            for (int i = 0; i < 4; i++)
            {
                Assert.Equal(expected[i].Slot, arr[i].GetProperty("slot").GetString());
                Assert.Equal(expected[i].Pos, arr[i].GetProperty("slot_position").GetInt32());
            }
        }
    }

    [Fact]
    public void Review_R11983_11_Transfer_of_worn_capacity_boosting_item_restores_item_when_post_removal_weight_fails()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("unequip-belt-via-transfer", () => {
              const belt = (party().members[0]?.belongings.equipment ?? []).find(i => i.id === "place-rules:load_belt");
              if (!belt) return "no belt";
              op({ op: "apply", do: { op: "transfer_item", place: belt.place, to: "pack" } });
              return undefined;
            });
            """);

        string rulesPath = Path.Combine(scratch.Root, "place-rules", "rules.json");
        string rulesJson = File.ReadAllText(rulesPath);
        int lastBracket = rulesJson.LastIndexOf(']');
        rulesJson = rulesJson[..lastBracket] + """
              ,
              { "type": "slot", "id": "waist", "name": "Waist", "kinds": ["belt"] },
              { "type": "item", "id": "load_belt", "name": "Belt of Burden", "kind": "belt", "weight": 1, "cost": 20, "currency": "gold", "tags": ["load_bearing"] },
              { "type": "item", "id": "brick", "name": "Lead Brick", "kind": "tool", "weight": 5, "cost": 2, "currency": "gold" }
            ]
            """;
        File.WriteAllText(rulesPath, rulesJson);

        string campPath = Path.Combine(scratch.Root, "place-camp", "campaign.json");
        string campJson = File.ReadAllText(campPath).Replace(
            "\"inventory\": { \"shared\": true, \"spaces\": 12 },",
            "\"inventory\": { \"shared\": true, \"spaces\": 12, \"max_weight\": \"5 + 10 * equipped(item.tag.load_bearing)\" },");
        File.WriteAllText(campPath, campJson);

        (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Definition beltDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:load_belt", out _)!;
        Definition brickDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:brick", out _)!;
        runner.State.Party[0].Equipment.Add(ItemCopy.Default(beltDef));
        runner.State.Inventory.Put(0, ItemCopy.Default(brickDef));

        // Removing load_belt drops shared max_weight from 15 to 5, so 5 (brick) + 1 (belt) > 5 MUST refuse AND leave belt worn!
        List<PlayFact> facts = Exec(runner, "unequip-belt-via-transfer");
        Assert.Contains(facts, f => f is RefusedFact);
        Assert.DoesNotContain(facts.OfType<TextFact>(), f => f.Text.StartsWith("Transferred", StringComparison.Ordinal));
        Assert.Single(runner.State.Party[0].Equipment.Copies, c => c.Item == beltDef);
        Assert.DoesNotContain(runner.State.Inventory.Copies, c => c.Item == beltDef);
    }

    [Fact]
    public void Review_R11983_12_Container_take_and_floor_split_keep_systemic_condition_timers_aligned_without_reload()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteWandAndShopFixture(scratch, """
            command("split-floor", () => {
              const first = items_in("floor:1,1")[0];
              if (!first) return "no floor item";
              op({ op: "apply", do: { op: "set_item_state", place: first.place, state: "engraving", value: expr_text("split-copy") } });
              return undefined;
            });
            """);

        string rulesPath = Path.Combine(scratch.Root, "place-rules", "rules.json");
        string rulesJson = File.ReadAllText(rulesPath);
        int lastBracket = rulesJson.LastIndexOf(']');
        rulesJson = rulesJson[..lastBracket] + """
              ,
              {
                "type": "condition",
                "id": "warm_glow",
                "name": "Warm Glow",
                "after_ms": 1000
              },
              {
                "type": "interaction",
                "id": "pluck_first",
                "verbs": ["pluck"],
                "target": { "kind": "object", "id": "puzzle_box" },
                "operations": [
                  { "op": "take_from_container", "place": "objitem:place-camp:hall@puzzle_box:0" }
                ]
              }
            ]
            """;
        File.WriteAllText(rulesPath, rulesJson);

        // Give hall a real-time clock (and omit turn-based actors) so `tick` advances the systemic ConditionClockIndex without reloading!
        string campPath = Path.Combine(scratch.Root, "place-camp", "campaign.json");
        var campArr = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(campPath))!.AsArray();
        var hallObj = campArr.Select(n => n!.AsObject()).Single(o => o["id"]?.GetValue<string>() == "hall");
        hallObj["clock"] = new System.Text.Json.Nodes.JsonObject { ["mode"] = "real_time" };
        hallObj.Remove("characters");
        File.WriteAllText(campPath, campArr.ToJsonString());

        (_, CampaignRunner runner) = LoadValidatedRunner(scratch, campDir);
        Definition wandDef = runner.Rules.Find(DefinitionTypes.Item, "place-rules:wand_of_sparks", out _)!;
        Definition glowDef = runner.Rules.Find(DefinitionTypes.Condition, "place-rules:warm_glow", out _)!;

        // 1. Put two wands in puzzle_box; put timed `warm_glow` (due at ElapsedMs + 1000) on the SECOND item (index 1).
        var box = runner.AreaObjects.ContainerOf(runner.State.Area, "puzzle_box")!;
        ItemCopy firstCopy = new(wandDef, new Dictionary<string, Value> { ["charges"] = Value.Of(1m), ["attuned"] = Value.Of(false), ["engraving"] = Value.Of("first") });
        ConditionSet secondConds = new();
        secondConds.Apply(glowDef, ConditionExpiry.GameMs(runner.State.Clock.ElapsedMs + 1000));
        ItemCopy secondCopy = new ItemCopy(wandDef, new Dictionary<string, Value> { ["charges"] = Value.Of(2m), ["attuned"] = Value.Of(false), ["engraving"] = Value.Of("second") })
            .WithConditions(secondConds);
        box.Value.Contents.Add(firstCopy);
        box.Value.Contents.Add(secondCopy);

        // 2. Also put a Count=2 floor stack with timed `warm_glow` (due at ElapsedMs + 1000) at (1, 1).
        ConditionSet floorConds = new();
        floorConds.Apply(glowDef, ConditionExpiry.GameMs(runner.State.Clock.ElapsedMs + 1000));
        ItemCopy floorCopy = ItemCopy.Default(wandDef).WithConditions(floorConds);
        runner.State.Features.FloorItems.Add(new FloorItem { Area = runner.State.Area, X = 1, Y = 1, Copy = floorCopy, Count = 2 });

        // Force the ConditionClockIndex to be built before mutating!
        Exec(runner, "tick 1");
        Assert.Single(box.Value.Contents[1].CopyConditionSet().Entries);

        // Shift box[1] -> box[0] via take_from_container on index 0, AND split the Count=2 floor stack via set_item_state!
        Assert.DoesNotContain(Exec(runner, "pluck puzzle_box"), f => f is RefusedFact);
        Assert.Single(box.Value.Contents);
        Assert.Equal("second", box.Value.Contents[0].State["engraving"].Text);

        Assert.DoesNotContain(Exec(runner, "split-floor"), f => f is RefusedFact);
        Assert.Equal(2, runner.State.Features.FloorItems.Count);

        // Advance game clock past expiry WITHOUT reloading: BOTH shifted box[0] AND BOTH split floor entries must expire cleanly!
        Exec(runner, "wait 2s");
        Assert.True(runner.State.Clock.ElapsedMs >= 1000);
        Assert.Empty(box.Value.Contents[0].CopyConditionSet().Entries);
        Assert.All(runner.State.Features.FloorItems, fi => Assert.Empty(fi.Copy.CopyConditionSet().Entries));
    }
}
