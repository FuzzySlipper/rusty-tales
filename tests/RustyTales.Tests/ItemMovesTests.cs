using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>Finding an item copy by its state wherever it is, and hearing of it when one changes hands (#12095).</summary>
public sealed class ItemMovesTests
{
    private const string Script = """
        const transfer = (what: InlineOp) => op({ op: "apply", creature: "lost.hero", do: what });
        const last = (text: string | null) => text === null ? "nowhere" : text.split("@").pop()!.split(".").pop()!;
        const place = (area: string | null) => area === null ? "" : ` in ${area.split(":").pop()}`;
        on("item.moved", (moved) => {
            say(`${moved.count} ${moved.item.split(":").pop()}${moved.state.serial ? ` ${moved.state.serial}` : ""}: ${last(moved.from)}${place(moved.from_area)} > ${last(moved.to)}${place(moved.to_area)}, ${moved.reason} by ${moved.by === null ? "nobody" : last(moved.by)}`);
            if (moved.place !== null && item_at(moved.place)?.id !== moved.item) throw new Error(`${moved.place} is wrong`);
            if (moved.item === "lost:hot_coal" && moved.to?.startsWith("character:")) transfer({ op: "transfer_item", place: moved.place!, to: "floor:3,0" });
            if (moved.item === "lost:ball" && moved.to !== null) transfer({ op: "transfer_item", place: moved.place!, to: moved.to === "vault" ? "pack:1" : "vault" });
        });
        command("find", (words) => {
            const found = words.length > 2 ? find_items("lost:gate", "serial", words[2]!) : find_items(`lost:${words[1]!}` as Ids["item"]);
            say(found.map((copy) => `${copy.holder}${copy.area === null ? "" : ` in ${copy.area}`} at ${copy.place}`).join("; ") || "nowhere");
        });
        command("badly", (words) => { say(String(words[1] === "key" ? find_items("lost:gate", "colour", "red").length : find_items("lost:gate", "serial", 7).length)); });
        command("mint", (words) => { op({ op: "apply", creature: "lost.hero", do: { op: "give_item", item: "lost:gate", state: { serial: `"${words[1]!}"` } } }); });
        command("have", (words) => { op({ op: "apply", creature: "lost.hero", do: { op: "give_item", item: `lost:${words[1]!}` as Ids["item"] } }); });
        command("carry", (words) => { transfer({ op: "transfer_item", from: words[1]!, to: words[2]!, item: `lost:${words[3]!}` as Ids["item"], count: words[4] ?? "1" }); });
        command("there-and-back", () => {
            transfer({ op: "transfer_item", from: "character:lost.hero", to: "floor:2,0", item: "lost:gate" });
            transfer({ op: "transfer_item", from: "floor:2,0", to: "pack:1", item: "lost:gate" });
        });
        const leave = () => transfer({ op: "transfer_item", from: "character:lost.hero", to: "floor:2,0", item: "lost:gate" });
        command("leave-and-go", () => { leave(); op({ op: "run_event", event: "lost:to_mill" }); });
        command("go-and-leave", () => { op({ op: "run_event", event: "lost:to_mill" }); leave(); });
        command("switch-gates", (words) => {
            transfer({ op: "take_item", place: find_items("lost:gate", "serial", words[1]!)[0]!.place });
            transfer({ op: "give_item", item: "lost:gate", state: { serial: `"${words[2]!}"` } });
        });
        command("hooks", () => { say(find_items("lost:hook").map((copy) => `${copy.count} at ${copy.place}, ${item_at(copy.place)!.count}, ${items_in("floor:0,0")[0]!.count}`).join("; ")); });
        command("leave-and-travel", () => { leave(); op({ op: "run_event", event: "lost:walk" }); });
        hook("party.defeat", () => ({ to: "lost:mill/start", pass_ms: 86400000 }));
        command("unload", () => {
            transfer({ op: "transfer_item", from: "character:lost.carter", to: "floor:1,0", item: "lost:satchel" });
            op({ op: "set_variable", variable: "lost:shift", value: 1 });
        });
        command("leave-and-fall", () => { leave(); transfer({ op: "kill" }); });
        command("dissolve", () => { op({ op: "set_temporary", character: "lost.porter.osk", lasts_ms: 0, items: "vanish" }); });
        command("strike-off", (words) => { op({ op: "manage_roster", action: "delete", member: words[1]! }); });
        command("send-off", (words) => {
            if (words[1] !== "laden") transfer({ op: "transfer_item", from: "character:lost.porter.osk", to: "floor:1,0", item: "lost:satchel" });
            if (words[1] === "away") op({ op: "set_position", character: "lost.porter.osk", position: null });
            else op({ op: "set_temporary", character: "lost.porter.osk", lasts_ms: 0 });
        });
        command("porter", () => { op({ op: "create_character", definition: "lost:porter", key: "osk", position: { area: "lost:mill", at: [1, 0] } }); });
        """;

    private static ModuleSet Load(TempModules scratch)
    {
        scratch.Module("tiny-rules", "ruleset");
        scratch.Write(Path.Combine("tiny-rules", "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "min": "0", "max": "10" }
            ]
            """);
        scratch.Module("tiny-art", "assets");
        string directory = scratch.Manifest("lost", """
            {
              "format": 1, "id": "lost", "kind": "campaign", "version": "0.1.0", "title": "Lost",
              "requires": [{ "id": "tiny-rules", "version": "^0.1.0" }, { "id": "tiny-art", "version": "^0.1.0" }], "provenance": "Test.",
              "scripts": { "files": ["scripts/lost.ts"] }
            }
            """);
        scratch.Write(Path.Combine("lost", "campaign.json"), """
            [
              { "type": "item_state", "id": "serial", "value_type": "text", "initial": "\"\"", "description": "The number stamped on it." },
              { "type": "item", "id": "gate", "name": "Sluice gate", "kind": "gear", "cost": 10, "currency": "tiny-rules:gold", "weight": 1, "state": { "serial": "\"\"" } },
              { "type": "item", "id": "nail", "name": "Nail", "kind": "gear", "cost": 2, "currency": "tiny-rules:gold", "weight": 0, "stackable": true },
              { "type": "item", "id": "hook", "name": "Hook", "kind": "gear", "cost": 2, "currency": "tiny-rules:gold", "weight": 0 },
              { "type": "item", "id": "hot_coal", "name": "Hot coal", "kind": "gear", "cost": 2, "currency": "tiny-rules:gold", "weight": 0 },
              { "type": "item", "id": "ball", "name": "Ball", "kind": "gear", "cost": 2, "currency": "tiny-rules:gold", "weight": 0 },
              { "type": "item", "id": "satchel", "name": "Satchel", "kind": "gear", "cost": 1, "currency": "tiny-rules:gold", "weight": 1, "container": { "spaces": 4 } },
              { "type": "recipe", "id": "hook_making", "name": "Hook", "inputs": [{ "item": "nail", "count": 2 }], "outputs": [{ "item": "hook" }] },
              { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 10 } } }, "belongings": { "balances": { "gold": 100 } } },
              { "type": "character", "id": "porter", "name": "Porter", "vitals": { "tracks": { "hp": { "current": 6 } } }, "belongings": { "pack": ["satchel"] } },
              { "type": "character", "id": "carter", "name": "Carter", "vitals": { "tracks": { "hp": { "current": 6 } } }, "belongings": { "pack": ["satchel"] },
                "position": { "area": "mill", "at": [1, 0] }, "behavior": { "movement": "still", "schedule": [{ "when": "campaign.var.shift == 1", "area": "camp", "at": [1, 0] }] } },
              { "type": "variable", "id": "shift", "value_type": "number", "initial": "0" },
              { "type": "event", "id": "stall", "kind": "shop", "text": "Gates.", "items": [{ "item": "hook" }] },
              { "type": "event", "id": "to_mill", "kind": "teleport", "area": "mill", "entry": "start" },
              { "type": "event", "id": "walk", "kind": "travel", "area": "mill", "entry": "start", "days": 1 },
              { "type": "area", "id": "camp", "name": "Camp", "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [{ "id": "crate", "name": "Crate", "kind": "chest", "at": [1, 0], "items": ["gate"], "container": { "spaces": 8 } }] },
              { "type": "area", "id": "mill", "name": "Mill", "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "campaign", "id": "quest", "name": "Quest", "start": { "area": "camp", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "inventory": { "shared": false, "spaces": 12 } }
            ]
            """);
        scratch.Write(Path.Combine("lost", "scripts", "lost.ts"), Script);
        using StringWriter output = new();
        int code = TalesCli.Run(["module", "validate", directory], output, scratch.Root, null);
        Assert.True(code == TalesCli.Ok, output.ToString());
        ModuleSet set = ModuleLoader.Load(directory, [scratch.Root], domains: TalesDomains.Default);
        Assert.Empty(set.Diagnostics);
        return set;
    }

    private sealed class Play : IDisposable
    {
        private readonly TempModules _scratch = new();
        private readonly ModuleSet _set;

        public Play()
        {
            _set = Load(_scratch);
            RuleSet rules = _set.Rules!;
            Definition campaign = rules.Find(DefinitionTypes.Campaign, "lost:quest", out _)!;
            Runner = new CampaignRunner(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 7));
            Runner.Begin(DeterministicRandom.Shared);
        }

        public CampaignRunner Runner { get; private set; }

        /// <summary>What a command, or <c>run EVENT</c>, had the script say, and what it refused.</summary>
        public string Say(string command)
        {
            List<PlayFact> facts = command.StartsWith("run ", StringComparison.Ordinal)
                ? Runner.RunEvent(_set.Rules!.Find(DefinitionTypes.Event, $"lost:{command[4..]}", out _)!, DeterministicRandom.Shared)
                : Runner.Execute(command, DeterministicRandom.Shared);
            return string.Join('\n', facts.Where(fact => fact is ScriptSaidFact or RefusedFact or ScriptRefusedFact or ScriptFailedFact)
                .Select(fact => fact switch { ScriptSaidFact said => said.Text, RefusedFact => "refused", _ => fact.Describe() }));
        }

        public void Reload()
        {
            List<ModuleDiagnostic> problems = [];
            CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(Runner.State, _set)), "save", _set, problems, []);
            Assert.Empty(problems);
            Runner = new CampaignRunner(_set.Rules!, state!);
        }

        public void Dispose() => _scratch.Dispose();
    }

    [Fact]
    public void A_stamped_gate_is_found_wherever_it_is()
    {
        using Play play = new();
        play.Say("mint g1");
        play.Say("mint g2");
        Assert.Equal("character:lost.hero in lost:camp at pack:lost.hero:1", play.Say("find gate g2"));

        // Left on a floor in another area, and found after a reload from where the player is now.
        play.Say("drop gate");
        play.Say("run to_mill");
        play.Reload();
        Assert.Equal("floor:0,0 in lost:camp at floor:lost:camp@0,0:0", play.Say("find gate g1"));
        Assert.Equal("nowhere", play.Say("find gate g3"));

        // Inside something else.
        play.Say("have satchel");
        Assert.Equal("", play.Say("stow 1/pack/2 1/pack/1"));
        Assert.Equal("character:lost.hero in lost:mill at pack:lost.hero:0/0", play.Say("find gate g2"));
        Assert.Equal("1 satchel: hero in mill > vault, stored by nobody\n1 gate g2: hero in mill > vault, stored by nobody", play.Say("carry pack vault satchel"));
        Assert.Equal("vault at vault:0/0", play.Say("find gate g2"));
    }

    [Fact]
    public void Looking_for_a_state_the_item_has_not_says_so()
    {
        using Play play = new();
        Assert.Contains("lost:gate carries no text item_state 'colour'", play.Say("badly key"));
        Assert.Contains("lost:gate carries no number item_state 'serial'", play.Say("badly value"));
    }

    [Fact]
    public void Each_move_is_told_of_once_whatever_moved_it()
    {
        using Play play = new();
        Assert.Equal("1 gate g1: nowhere > hero in camp, made by nobody", play.Say("mint g1"));
        Assert.Equal("1 gate g1: hero in camp > floor:0,0 in camp, dropped by hero", play.Say("drop gate"));
        Assert.Equal("1 gate g1: floor:0,0 in camp > hero in camp, taken by hero", play.Say("take gate"));
        Assert.Equal("1 gate g1: hero in camp > crate in camp, stored by nobody", play.Say("carry character:lost.hero object:crate gate"));
        Assert.Equal("1 gate: crate in camp > hero in camp, taken by nobody", play.Say("carry object:crate pack:1 gate"));
        Assert.Equal("1 gate: hero in camp > vault, stored by nobody", play.Say("carry pack vault gate"));
        play.Say("run stall");
        Assert.Equal("1 hook: nowhere > hero in camp, bought by nobody", play.Say("buy 1"));
        Assert.Equal("1 hook: hero in camp > nowhere, sold by hero", play.Say("sell 1"));
        play.Say("leave");

        // What was refused, came back, or a new character came with, isn't a move.
        Assert.Equal("refused", play.Say("drop gate"));
        Assert.Equal("1 gate g1: crate in camp > hero in camp, taken by nobody", play.Say("carry object:crate pack:1 gate"));
        Assert.Equal("", play.Say("there-and-back"));
        Assert.Equal("", play.Say("porter"));
        play.Reload();
        Assert.Equal("", play.Say("look"));
    }

    /// <summary>One copy put in the place of another that looks the same but for its number is one gone and one made.</summary>
    [Fact]
    public void A_copy_swapped_for_another_is_told_of()
    {
        using Play play = new();
        play.Say("mint g1");
        Assert.Equal("1 gate g2: nowhere > hero in camp, made by nobody\n1 gate g1: hero in camp > nowhere, consumed by nobody", play.Say("switch-gates g1 g2"));
    }

    /// <summary>from_area is where the holder let go of the item, whether they go elsewhere after that or before.</summary>
    [Fact]
    public void The_area_an_item_left_is_the_one_it_was_left_in()
    {
        using (Play play = new())
        {
            play.Say("mint g1");
            Assert.Equal("1 gate g1: hero in camp > floor:2,0 in camp, dropped by nobody", play.Say("leave-and-go"));
            Assert.Equal("lost:mill", play.Runner.State.Area.QualifiedId);
        }

        using (Play play = new())
        {
            play.Say("mint g1");
            Assert.Equal("1 gate g1: hero in mill > floor:2,0 in mill, dropped by nobody", play.Say("go-and-leave"));
        }

        using (Play play = new())
        {
            // On the way the party is on no map.
            play.Say("mint g1");
            Assert.Equal("1 gate g1: hero in camp > floor:2,0 in camp, dropped by nobody", play.Say("leave-and-travel"));
            Assert.Equal("lost:mill", play.Runner.State.Area.QualifiedId);
        }

        using (Play play = new())
        {
            // Brought back a day after they fell, the party is on no map in between, while Carter goes about their day.
            play.Say("mint g1");
            Assert.Equal("1 gate g1: hero in camp > floor:2,0 in camp, dropped by nobody", play.Say("leave-and-fall"));
            Assert.Equal("lost:mill", play.Runner.State.Area.QualifiedId);
        }

        using (Play play = new())
        {
            // Where a schedule has someone follows from what it reads: nothing moves them.
            Assert.Equal("1 satchel: carter in mill > floor:1,0 in camp, dropped by nobody", play.Say("unload"));
            Assert.Equal("lost:camp", Whereabouts.Of(new CampaignContext(play.Runner, null, []), play.Runner.State.Characters.AllCharacters.Find("lost.carter")!)!.Value.Area);
        }

        using (Play play = new())
        {
            play.Say("porter");
            Assert.Equal("1 satchel: osk in mill > floor:1,0 in mill, dropped by nobody", play.Say("send-off laden"));
        }

        // What someone takes with them out of the campaign goes from where they were.
        foreach (string how in new[] { "dissolve", "strike-off lost.porter.osk" })
        {
            using Play play = new();
            play.Say("porter");
            Assert.Equal("1 satchel: osk in mill > nowhere, destroyed by nobody", play.Say(how));
        }

        foreach (string how in new[] { "away", "for-good" })
        {
            using Play play = new();
            play.Say("porter");
            Assert.Equal("1 satchel: osk in mill > floor:1,0 in camp, dropped by nobody", play.Say($"send-off {how}"));
        }
    }

    [Fact]
    public void Whoever_throws_an_item_is_named()
    {
        using Play play = new();
        play.Say("mint g1");
        Assert.Equal("1 gate g1: hero in camp > floor:3,0 in camp, dropped by hero", play.Say("throw gate east"));
        Assert.Equal("refused", play.Say("throw gate east"));
    }

    /// <summary>Equal copies on one cell are kept as one entry, whose count says how many there are.</summary>
    [Fact]
    public void Copies_lying_together_are_counted()
    {
        using Play play = new();
        play.Say("have hook");
        play.Say("have hook");
        play.Say("drop hook");
        play.Say("drop hook");
        Assert.Equal("2 at floor:lost:camp@0,0:0, 2, 2", play.Say("hooks"));
        Assert.Equal("1 hook: floor:0,0 in camp > hero in camp, taken by hero", play.Say("take hook"));
        Assert.Equal("1 at pack:lost.hero:0, 1, 1; 1 at floor:lost:camp@0,0:0, 1, 1", play.Say("hooks"));
    }

    /// <summary>Of a stack, count says how many went; what is left of it stays, and what joins another is part of that.</summary>
    [Fact]
    public void Stacks_split_and_join()
    {
        using Play play = new();
        Character hero = play.Runner.State.Party[0];
        hero.Pack.Put(0, ItemCopy.Default(play.Runner.Rules.Find(DefinitionTypes.Item, "lost:nail", out _)!).WithCount(5));
        Assert.Equal("5 nail: nowhere > hero in camp, made by nobody", play.Say("look"));
        Assert.Equal("2 nail: hero in camp > nowhere, consumed by hero\n1 hook: nowhere > hero in camp, made by nobody", Sorted(play.Say("craft hook_making")));
        Assert.Equal(3, hero.Pack.CopyAt(0)!.Count);
        Assert.Equal("", play.Say("split 1/pack/1 1"));
        Assert.Equal(2, hero.Pack.Copies.Count(copy => copy.Item.Id == "nail"));
        string dropped = play.Say("drop nail");
        Assert.Matches("^[12] nail: hero in camp > floor:0,0 in camp, dropped by hero$", dropped);
    }

    /// <summary>What a script does about a move is told of in its turn, and one that never stops is reported.</summary>
    [Fact]
    public void A_script_may_move_what_was_moved()
    {
        using Play play = new();
        Assert.Equal("1 hot_coal: nowhere > hero in camp, made by nobody\n1 hot_coal: hero in camp > floor:3,0 in camp, dropped by nobody", play.Say("have hot_coal"));
        RuleFailure restless = Assert.Throws<RuleFailure>(() => play.Say("have ball"));
        Assert.Equal("items.restless", restless.Diagnostic.Rule);
    }

    private static string Sorted(string lines) => string.Join('\n', lines.Split('\n').OrderDescending(StringComparer.Ordinal));
}
