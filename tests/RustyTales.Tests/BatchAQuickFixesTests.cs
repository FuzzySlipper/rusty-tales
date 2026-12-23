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
using RustyTales.Sdk.Scripts;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for Batch A quick fixes:
/// #12115 (shop numeric stock initial), #12126 (frozen array slice on command &amp; extendCommand words),
/// #12096 (dialogue.input verb field), #12103 (give_item to/silent &amp; take_item silent),
/// and #12152 (zero-time command settling due simulation group messages).
/// </summary>
public sealed class BatchAQuickFixesTests
{
    [Fact]
    public void ShopStockVariableWithPlainNumericInitial_ReportsDiagnosticInsteadOfCrashing()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "shopnum-rules");
        string campDir = Path.Combine(scratch.Root, "shopnum-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(campDir);

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "shopnum-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "ShopNum Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
          { "type": "item", "id": "tinder", "name": "Tinder", "kind": "misc", "cost": 5, "currency": "gold", "weight": 1 }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "shopnum-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "ShopNum Camp",
          "provenance": "Test.",
          "requires": [
            { "id": "shopnum-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ]
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "ShopNum",
            "start": { "area": "town", "entry": "start" }
          },
          { "type": "variable", "id": "stock", "value_type": "number", "initial": 3 },
          {
            "type": "event",
            "id": "stall",
            "kind": "shop",
            "text": "Stall",
            "items": [{ "item": "shopnum-rules:tinder", "stock": "stock" }]
          },
          {
            "type": "area",
            "id": "town",
            "name": "Town",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          }
        ]
        """);

        using StringWriter sw = new();
        int code = TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default);
        string output = sw.ToString();
        Assert.True(code == TalesCli.Ok, output);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, [], seed: 1);
        Assert.Equal(3m, state.Variables["stock"].Number);

        // Fractional/negative numeric initial reports a clean diagnostic instead of crashing.
        File.WriteAllText(Path.Combine(campDir, "defs.json"), File.ReadAllText(Path.Combine(campDir, "defs.json")).Replace("\"initial\": 3", "\"initial\": 2.5", StringComparison.Ordinal));
        using StringWriter badSw = new();
        int badCode = TalesCli.Run(["module", "validate", campDir, "--json"], badSw, scratch.Root, TalesDomains.Default);
        Assert.NotEqual(TalesCli.Ok, badCode);
        Assert.Contains("event.shop.stock-integral", badSw.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", badSw.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CommandAndExtendCommandWordsSlice_DialogueVerb_GiveTakeToAndSilent_And_ZeroTimeGroupWake()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "batcha-rules");
        string campDir = Path.Combine(scratch.Root, "batcha-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "batcha-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Batch A Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "10" },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "item_state", "id": "serial", "value_type": "text", "initial": "''" },
          { "type": "item", "id": "gate", "name": "Sluice Gate", "kind": "misc", "cost": 0, "currency": "gold", "weight": 1, "state": { "serial": "''" } },
          { "type": "item", "id": "apple", "name": "Apple", "kind": "misc", "cost": 1, "currency": "gold", "weight": 0.2 },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "levels": [{ "xp": 0 }]
          },
          {
            "type": "spell",
            "id": "conjure_gate",
            "name": "Conjure Gate",
            "school": "conjuration",
            "lists": { "mage": 1 },
            "range": "touch",
            "duration": "instant",
            "area": "one container",
            "casting_time": "1 action",
            "description": "Conjures a sluice gate into a targeted container.",
            "field": {
              "target": "object",
              "operations": [
                { "op": "give_item", "item": "batcha-rules:gate", "count": "1", "to": "target", "state": { "serial": "'G-SPELL'" } }
              ]
            }
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "batcha-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Batch A Camp",
          "provenance": "Test.",
          "requires": [
            { "id": "batcha-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "schemas": {
            "Post": { "record": { "heard": "number" } },
            "PostMessage": { "tagged": { "tag": "kind", "variants": { "note": {} } } }
          },
          "scripts": {
            "files": ["scripts/batcha.ts"],
            "state": {
              "tags": { "type": "string[]", "default": ["x", "y", "z"] }
            },
            "simulations": {
              "post": { "state": "Post", "message": "PostMessage" }
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Batch A",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["ada", "borin"]
          },
          {
            "type": "character",
            "id": "ada",
            "name": "Ada",
            "progression": { "levels": [{ "class": "batcha-rules:mage", "gain": 0 }] },
            "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
            "stats": { "str": 10 },
            "spells": { "known": ["batcha-rules:conjure_gate"] },
            "belongings": {}
          },
          {
            "type": "character",
            "id": "borin",
            "name": "Borin",
            "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
            "stats": { "str": 10 },
            "belongings": {}
          },
          {
            "type": "character",
            "id": "porter",
            "name": "Porter",
            "position": { "area": "hall", "at": [0, 0] },
            "services": { "talk": "chat" }
          },
          {
            "type": "event",
            "id": "chat",
            "kind": "ask",
            "speaker": "Porter",
            "text": "Porter listens.",
            "scripted": true
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Hall",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } },
            "objects": [
              {
                "id": "crate",
                "name": "Upper Crate",
                "at": [0, 0],
                "container": { "spaces": 1 }
              },
              {
                "id": "spell_crate",
                "name": "Spell Crate",
                "at": [0, 0],
                "container": { "spaces": 1 }
              }
            ]
          }
        ]
        """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "batcha.ts"), """
        // #12126: slice(start > 0) on command words, extendCommand decide/run, party(), and saved arrays.
        command("words", (words, state) => {
          const s1 = JSON.stringify(words.slice(1));
          const s13 = JSON.stringify(words.slice(1, 3));
          const members = party().members.slice(1).map((m) => m.name).join(",");
          const saved = (state.tags as readonly string[]).slice(1).join(",");
          say(`CMD:${s1}|${s13}|${members}|${saved}`);
        });

        extendCommand("look", {
          owner: "interaction",
          decide: (words) =>
            JSON.stringify(words.slice(1)) === '["sliceprobe","x","y"]'
            && JSON.stringify(words.slice(1, 3)) === '["sliceprobe","x"]'
              ? "take"
              : "pass",
          run: (words) => {
            say(`EXT:${JSON.stringify(words.slice(1))}|${JSON.stringify(words.slice(1, 3))}`);
          },
        });

        // #12096: dialogue.input receives query.verb ("ask", "tell", or "") while keeping raw/normalized_input.
        hook("dialogue.input", (q) => {
          return JSON.stringify({
            handled: true,
            text: `VERB=${q.verb}|RAW=${q.raw_input}|NORM=${q.normalized_input}`,
          });
        });

        // #12103: give_item direct to object/floor/bad destination and silent give/take.
        command("place-gate-crate", () => {
          op({ op: "apply", do: { op: "give_item", item: "batcha-rules:gate", count: "1", to: "object:crate", state: { serial: "'G-1'" } } });
        });
        command("place-gate-floor", () => {
          op({ op: "apply", do: { op: "give_item", item: "batcha-rules:gate", count: "1", to: "floor:0,0", state: { serial: "'G-2'" } } });
        });
        command("place-gate-bad", () => {
          op({ op: "apply", do: { op: "give_item", item: "batcha-rules:gate", count: "1", to: "object:missing", state: { serial: "'G-BAD'" } } });
        });
        command("place-gate-blank-to", () => {
          op({ op: "apply", do: { op: "give_item", item: "batcha-rules:gate", count: "1", to: "   " } });
        });
        command("place-gate-blank-place", () => {
          op({ op: "apply", do: { op: "give_item", item: "batcha-rules:gate", count: "1", place: "" } });
        });
        command("give-apple-silent", () => {
          op({ op: "apply", do: { op: "give_item", item: "batcha-rules:apple", count: "1", silent: true } });
        });
        command("take-apple-silent", () => {
          op({ op: "apply", do: { op: "take_item", item: "batcha-rules:apple", count: "1", silent: true } });
        });

        // #12152: simulation wakes immediately at end of zero-time command when message is due now.
        simulation("post", {
          wake(group) {
            return { state: { heard: group.state.heard + group.messages.length } };
          },
        });
        command("found", () => {
          op({ op: "start_group", simulation: "post", group: "town", state: { heard: 0 } });
        });
        command("write", () => {
          op({ op: "send", simulation: "post", group: "town", message: { kind: "note" } });
          op({ op: "settle_moment" });
        });
        command("heard", () => {
          const s = group_state("post", "town") as { heard: number } | null;
          say(`HEARD:${s ? s.heard : -1}`);
        });
        """);

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11));
        runner.Begin(DeterministicRandom.Shared);

        // 1) #12126: frozen array slice on command words, extendCommand, party(), and saved list.
        string cmdSlice = string.Join("\n", runner.Execute("words a b c", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("CMD:[\"a\",\"b\",\"c\"]|[\"a\",\"b\"]|Borin|y,z", cmdSlice, StringComparison.Ordinal);

        string extSlice = string.Join("\n", runner.Execute("look sliceprobe x y", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("EXT:[\"sliceprobe\",\"x\",\"y\"]|[\"sliceprobe\",\"x\"]", extSlice, StringComparison.Ordinal);

        // 2) #12096: dialogue.input verb for one-shot tell <actor> about <topic>, plus ask/tell/tell-about/bare inside open conversation AND via CLI `tales play`.
        string oneShotTell = string.Join("\n", runner.Execute("tell Porter about gate", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("VERB=tell|RAW=gate|NORM=gate", oneShotTell, StringComparison.Ordinal);

        Assert.DoesNotContain(runner.Execute("talk Porter", DeterministicRandom.Shared), f => f is RefusedFact);
        string inAsk = string.Join("\n", runner.Execute("ask gate", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("VERB=ask|RAW=gate|NORM=gate", inAsk, StringComparison.Ordinal);
        string inTell = string.Join("\n", runner.Execute("tell gate", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("VERB=tell|RAW=gate|NORM=gate", inTell, StringComparison.Ordinal);
        string inTellAbout = string.Join("\n", runner.Execute("tell Porter about gate", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("VERB=tell|RAW=gate|NORM=gate", inTellAbout, StringComparison.Ordinal);
        string inBare = string.Join("\n", runner.Execute("gate", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("VERB=|RAW=gate|NORM=gate", inBare, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Execute("bye", DeterministicRandom.Shared), f => f is RefusedFact);

        string cliScript = Path.Combine(scratch.Root, "dialogue-verb.txt");
        File.WriteAllText(cliScript, "talk Porter\nask gate\ntell gate\ntell Porter about gate\ngate\nbye\n");
        using (StringWriter cliOut = new())
        {
            int cliCode = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--script", cliScript, "--seed", "11", "--fail-on-refusal"], cliOut, scratch.Root, TalesDomains.Default);
            string transcript = cliOut.ToString();
            Assert.True(cliCode == TalesCli.Ok, transcript);
            int idx1 = transcript.IndexOf("VERB=ask|RAW=gate|NORM=gate", StringComparison.Ordinal);
            int idx2 = transcript.IndexOf("VERB=tell|RAW=gate|NORM=gate", idx1 + 1, StringComparison.Ordinal);
            int idx3 = transcript.IndexOf("VERB=tell|RAW=gate|NORM=gate", idx2 + 1, StringComparison.Ordinal);
            int idx4 = transcript.IndexOf("VERB=|RAW=gate|NORM=gate", idx3 + 1, StringComparison.Ordinal);
            Assert.True(idx1 >= 0 && idx2 > idx1 && idx3 > idx2 && idx4 > idx3, transcript);
        }

        // 3) #12103: direct give_item to crate and floor, atomic refusal on bad/full destination, silent give/take.
        List<PlayFact> crateFacts = runner.Execute("place-gate-crate", DeterministicRandom.Shared);
        Assert.DoesNotContain(crateFacts, f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.DoesNotContain(crateFacts, f => f.Describe().Contains("Received", StringComparison.Ordinal));
        Assert.Empty(runner.State.Inventory.Copies);
        Assert.All(runner.State.Party, m => Assert.Empty(m.Pack.Copies));
        var crateContainer = runner.AreaObjects.ContainerOf(runner.State.Area, "crate");
        Assert.NotNull(crateContainer);
        ItemCopy crateCopy = Assert.Single(crateContainer!.Value.Contents);
        Assert.Equal("G-1", crateCopy.State["serial"].Text);

        // Second put into full 1-space crate must refuse and leave nothing in pack or crate.
        List<PlayFact> fullCrateFacts = runner.Execute("place-gate-crate", DeterministicRandom.Shared);
        Assert.Contains(fullCrateFacts, f => f is RefusedFact);
        Assert.Single(crateContainer.Value.Contents);
        Assert.Empty(runner.State.Inventory.Copies);

        // Missing or blank explicit destinations must refuse and create nothing anywhere (R12103-2).
        List<PlayFact> badDestFacts = runner.Execute("place-gate-bad", DeterministicRandom.Shared);
        Assert.Contains(badDestFacts, f => f is RefusedFact);
        List<PlayFact> blankToFacts = runner.Execute("place-gate-blank-to", DeterministicRandom.Shared);
        Assert.Contains(blankToFacts, f => f is RefusedFact);
        List<PlayFact> blankPlaceFacts = runner.Execute("place-gate-blank-place", DeterministicRandom.Shared);
        Assert.Contains(blankPlaceFacts, f => f is RefusedFact);
        Assert.Empty(runner.State.Inventory.Copies);
        Assert.All(runner.State.Party, m => Assert.Empty(m.Pack.Copies));
        Assert.Empty(runner.State.Features.FloorItems);

        // Object-targeted field spell with explicit to: "target" places copy in crate and refuses when full without touching caster pack (R12103-1).
        List<PlayFact> spellIntoEmpty = runner.Execute("cast 1 conjure_gate spell_crate", DeterministicRandom.Shared);
        Assert.DoesNotContain(spellIntoEmpty, f => f is RefusedFact or ScriptFailedFact);
        var spellCrate = runner.AreaObjects.ContainerOf(runner.State.Area, "spell_crate");
        Assert.NotNull(spellCrate);
        ItemCopy spellCopy = Assert.Single(spellCrate!.Value.Contents);
        Assert.Equal("G-SPELL", spellCopy.State["serial"].Text);
        Assert.Empty(runner.State.Inventory.Copies);
        Assert.All(runner.State.Party, m => Assert.Empty(m.Pack.Copies));

        List<PlayFact> spellIntoFull = runner.Execute("cast 1 conjure_gate spell_crate", DeterministicRandom.Shared);
        Assert.Contains(spellIntoFull, f => f is RefusedFact);
        Assert.Single(spellCrate.Value.Contents);
        Assert.Empty(runner.State.Inventory.Copies);
        Assert.All(runner.State.Party, m => Assert.Empty(m.Pack.Copies));

        // Direct put onto floor cell.
        List<PlayFact> floorFacts = runner.Execute("place-gate-floor", DeterministicRandom.Shared);
        Assert.DoesNotContain(floorFacts, f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.DoesNotContain(floorFacts, f => f.Describe().Contains("Received", StringComparison.Ordinal));
        FloorItem floorItem = Assert.Single(runner.State.Features.FloorItems);
        Assert.Equal("G-2", floorItem.Copy.State["serial"].Text);

        // Silent give_item and take_item suppress player-facing Received / Consumed text.
        List<PlayFact> silentGive = runner.Execute("give-apple-silent", DeterministicRandom.Shared);
        Assert.DoesNotContain(silentGive, f => f.Describe().Contains("Received", StringComparison.Ordinal));
        Assert.Contains(runner.State.Party.SelectMany(m => m.Pack.Copies).Concat(runner.State.Inventory.Copies), c => c.Item.Id == "apple");
        List<PlayFact> silentTake = runner.Execute("take-apple-silent", DeterministicRandom.Shared);
        Assert.DoesNotContain(silentTake, f => f.Describe().Contains("Consumed", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.State.Party.SelectMany(m => m.Pack.Copies).Concat(runner.State.Inventory.Copies), c => c.Item.Id == "apple");

        // 4) #12152: zero-time command sends a due-now message; next zero-time read sees it immediately.
        Assert.DoesNotContain(runner.Execute("found", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        Assert.DoesNotContain(runner.Execute("write", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        string heard1 = string.Join("\n", runner.Execute("heard", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("HEARD:1", heard1, StringComparison.Ordinal);

        Assert.DoesNotContain(runner.Execute("write", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        string heard2 = string.Join("\n", runner.Execute("heard", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("HEARD:2", heard2, StringComparison.Ordinal);
    }
}
