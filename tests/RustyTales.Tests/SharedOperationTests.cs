using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>An operation does the same whether a list in data or a script's <c>op(...)</c> runs it (#12072).</summary>
public sealed class SharedOperationTests
{
    private const string Yard = """
        {
          "type": "area", "id": "arena", "name": "Yard",
          "map": ["+--+--+--+--+--+--+", "|                 |", "+  +  +  +  +  +  +", "|                 |", "+  +  +  +  +  +  +", "|                 |", "+--+--+--+--+--+--+"],
          "entries": { "start": { "at": [2, 1], "facing": "north" } },
          "objects": [
            { "id": "crate", "name": "Crate", "kind": "crate", "at": [3, 1], "blocking": true, "movable": true },
            { "id": "rock", "name": "Rock", "kind": "rock", "at": [0, 0], "blocking": true, "movable": false }
          ],
          "characters": [ { "id": "guard", "name": "Guard", "position": { "at": [5, 2] }, "look": { "sprite": "art:figure" }, "behavior": { "movement": "script", "initial_state": "calm" } } ]
        },
        { "type": "variable", "id": "mood", "value_type": "text", "initial": "'calm'" }
        """;

    /// <summary>What a script passes, the same thing as data writes it, and whether it is refused.</summary>
    public static TheoryData<string, string, bool> Operations => new()
    {
        { """{ op: "spawn_object", id: "lamp", kind: "lamp", name: "Lamp", at: [4, 0], tags: ["light"], state: { lit: "true" } }""", "", false },
        { """{ op: "spawn_object", id: "lamp", kind: "lamp", at: [3, 1], blocking: true }""", "", true },
        { """{ op: "destroy_object", id: "crate" }""", "", false },
        { """{ op: "destroy_object", id: "nothing" }""", "", true },
        { """{ op: "move_object", id: "crate", direction: "east", steps: 2 }""", """{ op: "move_object", id: "crate", direction: "east", steps: "2" }""", false },
        { """{ op: "move_object", id: "crate", direction: "east", steps: "1+1" }""", "", false },
        { """{ op: "move_object", id: "crate", direction: "away" }""", "", false },
        { """{ op: "move_object", id: "crate", direction: "toward" }""", "", true },
        { """{ op: "move_object", id: "crate", direction: "right" }""", "", false },
        { """{ op: "move_object", id: "crate", at: [5, 0] }""", "", false },
        { """{ op: "move_object", id: "crate", area: "camp:nowhere", direction: "east" }""", "", true },
        { """{ op: "slide_object", id: "crate", direction: "east" }""", "", false },
        { """{ op: "slide_object", id: "rock", direction: "north" }""", "", false },
        { """{ op: "slide_object", id: "nothing", direction: "north" }""", "", true },
        { """{ op: "attach_object", id: "crate" }""", "", false },
        { """{ op: "detach_object", id: "crate" }""", "", false },
        { """{ op: "set_object_state", id: "crate", state: "open", value: "yes", add_tag: "looted" }""", """{ op: "set_object_state", id: "crate", state: "open", value: "'yes'", add_tag: "looted" }""", false },
        { """{ op: "set_object_state", id: "crate", state: "locked", value: true }""", """{ op: "set_object_state", id: "crate", state: "locked", value: "true" }""", false },
        { """{ op: "set_object_state", id: "nothing", state: "open", value: "yes" }""", """{ op: "set_object_state", id: "nothing", state: "open", value: "'yes'" }""", true },
        { """{ op: "move_character", character: "camp.arena.guard", direction: "west", steps: 2 }""", "", false },
        { """{ op: "move_character", character: "nobody", direction: "west" }""", "", true },
        { """{ op: "set_behavior", character: "camp.arena.guard", state: "angry" }""", "", false },
        { """{ op: "push_party", direction: "west", distance: 2 }""", "", false },
        { """{ op: "push_party", direction: "east" }""", "", true },
        { """{ op: "push_party", direction: "east", failed_text: "You brace." }""", "", false },
        { """{ op: "advance_time", hours: 2, minutes: 30, reason: "wait" }""", """{ op: "advance_time", hours: "2", minutes: "30", reason: "wait" }""", false },
        { """{ op: "advance_time", hours: -1 }""", """{ op: "advance_time", hours: "-1" }""", true },
        { """{ op: "map_set", map: "marks", key: "oak", value: -3 }""", """{ op: "map_set", map: "marks", key: "'oak'", value: "-3" }""", false },
        { """{ op: "map_add", scope: "campaign", map: "marks", key: 12, amount: 5 }""", """{ op: "map_add", scope: "campaign", map: "marks", key: "12", amount: "5" }""", false },
        { """{ op: "map_remove", map: "marks", key: "elm" }""", """{ op: "map_remove", map: "marks", key: "'elm'" }""", false },
        { """{ op: "bit_set", bitset: "flags", index: 4 }""", """{ op: "bit_set", bitset: "flags", index: "4" }""", false },
        { """{ op: "bit_set", bitset: "flags", index: -4 }""", """{ op: "bit_set", bitset: "flags", index: "-4" }""", true },
        { """{ op: "bit_toggle", bitset: "flags", index: 9 }""", """{ op: "bit_toggle", bitset: "flags", index: "9" }""", false },
        { """{ op: "set_variable", variable: "camp:mood", value: "angry" }""", """{ op: "set_variable", variable: "camp:mood", value: "'angry'" }""", false },
        { """{ op: "set_modifier", source: "blessing", scope: "xp", value: 1.5 }""", "", false },
        { """{ op: "clear_modifier", source: "blessing" }""", "", false },
    };

    [Theory]
    [MemberData(nameof(Operations))]
    public void AnOperation_DoesTheSameFromDataAndFromAScript(string script, string data, bool refused)
    {
        using TempModules scratch = new();
        CampaignRunner first = FailedHookTests.Start(scratch, $$"""
            command("direct", () => { op({{script}} as never); });
            command("listed", () => { op({ op: "apply", do: {{(data.Length == 0 ? script : data)}} } as never); });
            """, Yard);
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "camp"), [scratch.Root], domains: TalesDomains.Default);

        (string save, string? why) direct = Run(first.Rules, set, "direct");
        (string save, string? why) listed = Run(first.Rules, set, "listed");

        Assert.Equal(refused, direct.why is not null);
        Assert.Equal(direct.why, listed.why);
        Assert.Equal(direct.save, listed.save);
    }

    [Fact]
    public void AnObjectStoppedPartway_StaysWhereItGotTo()
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, """command("shove", () => { op({ op: "move_object", id: "crate", direction: "east", steps: 5 }); });""", Yard);

        runner.Execute("shove", DeterministicRandom.Shared);

        BoardObject crate = runner.Board.Find(runner.State.Area, "crate")!;
        Assert.Equal((5, 1), (crate.X, crate.Y));
    }

    private static (string Save, string? Refusal) Run(RuleSet rules, ModuleSet set, string command)
    {
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
        runner.Begin(DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> facts = runner.Execute(command, DeterministicRandom.Shared);
        Assert.DoesNotContain(facts, fact => fact is ScriptFailedFact);
        string? refusal = facts.Select(fact => fact switch
        {
            RefusedFact refused => refused.Reason,
            ScriptRefusedFact refused => refused.Reason,
            _ => null,
        }).SingleOrDefault(reason => reason is not null);
        return (SaveFile.ToJson(runner.State, set), refusal);
    }
}
