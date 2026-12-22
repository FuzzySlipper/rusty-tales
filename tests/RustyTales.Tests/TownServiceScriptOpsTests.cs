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
using RustyTales.Sdk.Scripts;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #11992: typed script operations for tavern roster transitions
/// (`roster_add`, `roster_remove`, `roster_swap`, `recover_stranded`), vault coin transfers
/// (`vault_deposit_coin`, `vault_withdraw_coin`), and trainer `reclass_character`.
/// </summary>
public sealed class TownServiceScriptOpsTests
{
    [Fact]
    public void RosterVaultAndTrainingScriptOps_WorkEndToEnd_And_EnforceGatesAndBalances()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "townops-rules");
        string campDir = Path.Combine(scratch.Root, "townops-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "townops-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Town Service Script Ops Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "feature", "id": "focus", "name": "Arcane Focus", "kind": "feat" },
          {
            "type": "class",
            "id": "fighter",
            "name": "Fighter",
            "levels": [{ "xp": 0, "hp": "10" }, { "xp": 100, "hp": "8" }]
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "levels": [{ "xp": 0, "hp": "6", "grants": [{ "kind": "feat", "count": 1 }] }]
          },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["str"],
            "array": [10]
          },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Standard",
            "kind": "experience",
            "experience": "class",
            "reclass": {
              "keep_hp": true,
              "keep_spells": true,
              "cost": "25",
              "currency": "gold"
            }
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "townops-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Town Service Script Ops Campaign",
          "provenance": "Test.",
          "requires": [
            { "id": "townops-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/townops.ts"]
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "TownOps Campaign",
            "start": { "area": "town", "entry": "start" },
            "party": { "min": 1, "max": 2 },
            "starting_party": ["ada"],
            "starting_roster": ["borin", "cora"]
          },
          {
            "type": "npc",
            "id": "ada",
            "character": {
              "id": "ada",
              "name": "Ada",
              "race": "townops-rules:human",
              "creation": "townops-rules:standard",
              "levels": [{ "class": "townops-rules:fighter", "gain": 10 }],
              "experience": 50,
              "attributes": { "str": 12 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": { "gold": 100 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "borin",
            "character": {
              "id": "borin",
              "name": "Borin",
              "race": "townops-rules:human",
              "creation": "townops-rules:standard",
              "levels": [{ "class": "townops-rules:fighter", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 12 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": { "gold": 20 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "cora",
            "character": {
              "id": "cora",
              "name": "Cora",
              "race": "townops-rules:human",
              "creation": "townops-rules:standard",
              "levels": [{ "class": "townops-rules:fighter", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 12 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": { "gold": 10 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "event",
            "id": "inn",
            "kind": "tavern",
            "text": "Welcome to the tavern."
          },
          {
            "type": "event",
            "id": "bank",
            "kind": "vault",
            "text": "Your vault awaits."
          },
          {
            "type": "event",
            "id": "guild",
            "kind": "training",
            "text": "Train or reclass here."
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
        File.WriteAllText(Path.Combine(campDir, "scripts", "townops.ts"), """
        command("open-tavern", () => { op({ op: "run_event", event: "townops-camp:inn" }); });
        command("open-vault", () => { op({ op: "run_event", event: "townops-camp:bank" }); });
        command("open-trainer", () => { op({ op: "run_event", event: "townops-camp:guild" }); });

        // Out-of-gate probes (must refuse cleanly with script_refused):
        command("probe-add-closed", () => { op({ op: "roster_add", roster: "townops-camp.borin" }); });
        command("probe-deposit-closed", () => { op({ op: "vault_deposit_coin", amount: 60, currency: "townops-rules:gold" }); });
        command("probe-reclass-closed", () => { op({ op: "reclass_character", member: "townops-camp.ada", class: "townops-rules:mage", features: ["townops-rules:focus"] }); });

        // Gated tavern script forms using roster_add / roster_remove / roster_swap:
        addCommandForm("add", {
          syntax: "add script <roster>",
          description: "Add a reserve roster member via roster_add.",
          gate: "tavern",
          decide: (words) => words.length === 3 && words[1] === "script" ? "take" : "pass",
          run: (words) => { op({ op: "roster_add", roster: words[2] ?? "" }); }
        });
        addCommandForm("swap", {
          syntax: "swap script <member> <roster>",
          description: "Swap party and roster via roster_swap.",
          gate: "tavern",
          decide: (words) => words.length === 4 && words[1] === "script" ? "take" : "pass",
          run: (words) => { op({ op: "roster_swap", member: words[2] ?? "", roster: words[3] ?? "" }); }
        });
        addCommandForm("remove", {
          syntax: "remove script <member>",
          description: "Remove party member via roster_remove.",
          gate: "tavern",
          decide: (words) => words.length === 3 && words[1] === "script" ? "take" : "pass",
          run: (words) => { op({ op: "roster_remove", member: words[2] ?? "" }); }
        });

        command("recover-first", () => { op({ op: "recover_stranded", index: 1 }); });
        command("recover-all", () => { op({ op: "recover_stranded" }); });

        // Gated vault script forms using vault_deposit_coin / vault_withdraw_coin:
        addCommandForm("deposit-coin", {
          syntax: "deposit-coin script <amount>",
          description: "Deposit coin via vault_deposit_coin.",
          gate: "vault",
          decide: (words) => words.length === 3 && words[1] === "script" ? "take" : "pass",
          run: (words) => { op({ op: "vault_deposit_coin", amount: Number(words[2]), currency: "townops-rules:gold" }); }
        });
        addCommandForm("withdraw-coin", {
          syntax: "withdraw-coin script <amount>",
          description: "Withdraw coin via vault_withdraw_coin.",
          gate: "vault",
          decide: (words) => words.length === 3 && words[1] === "script" ? "take" : "pass",
          run: (words) => { op({ op: "vault_withdraw_coin", amount: Number(words[2]) }); }
        });

        // Gated trainer script form using reclass_character:
        addCommandForm("reclass", {
          syntax: "reclass script <member>",
          description: "Reclass member to mage via reclass_character.",
          gate: "training",
          decide: (words) => words.length === 3 && words[1] === "script" ? "take" : "pass",
          run: (words) => { op({ op: "reclass_character", member: words[2] ?? "", class: "townops-rules:mage", features: ["townops-rules:focus"] }); }
        });
        """);

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify tales.d.ts and `tales schema scripts` document all 7 new operations.
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        foreach (string opName in new[] { "roster_add", "roster_remove", "roster_swap", "recover_stranded", "vault_deposit_coin", "vault_withdraw_coin", "reclass_character" })
        {
            Assert.Contains($"\"{opName}\"", dts, StringComparison.Ordinal);
        }

        using (StringWriter schemaSw = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "scripts"], schemaSw, scratch.Root, TalesDomains.Default));
            string schemaTxt = schemaSw.ToString();
            foreach (string opName in new[] { "roster_add", "roster_remove", "roster_swap", "recover_stranded", "vault_deposit_coin", "vault_withdraw_coin", "reclass_character" })
            {
                Assert.Contains(opName, schemaTxt, StringComparison.Ordinal);
            }
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 19));
        runner.Begin(DeterministicRandom.Shared);
        string adaId = runner.State.Party[0].Id;
        string borinId = runner.State.Roster[0].Id;
        string coraId = runner.State.Roster[1].Id;

        // 1) Gate refusals when tavern/vault/trainer are NOT open:
        Assert.Contains(runner.Execute("probe-add-closed", DeterministicRandom.Shared), f => f is ScriptRefusedFact);
        Assert.Contains(runner.Execute("probe-deposit-closed", DeterministicRandom.Shared), f => f is ScriptRefusedFact);
        Assert.Contains(runner.Execute("probe-reclass-closed", DeterministicRandom.Shared), f => f is ScriptRefusedFact);

        // 2) Open tavern: roster_add (Borin), capacity refusal on Cora (max=2), roster_swap (Borin <-> Cora), roster_remove (Cora), leave:
        Assert.DoesNotContain(runner.Execute("open-tavern", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.DoesNotContain(runner.Execute("add script townops-camp.borin", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal([adaId, borinId], runner.State.Party.Select(c => c.EffectiveId).ToArray());

        Assert.Contains(runner.Execute("add script townops-camp.cora", DeterministicRandom.Shared), f => f is ScriptRefusedFact);
        Assert.DoesNotContain(runner.Execute("swap script townops-camp.borin townops-camp.cora", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal([adaId, coraId], runner.State.Party.Select(c => c.EffectiveId).ToArray());
        Assert.Equal([borinId], runner.State.Roster.Select(c => c.EffectiveId).ToArray());

        Assert.DoesNotContain(runner.Execute("remove script townops-camp.cora", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal([adaId], runner.State.Party.Select(c => c.EffectiveId).ToArray());
        Assert.Equal([borinId, coraId], runner.State.Roster.Select(c => c.EffectiveId).ToArray());
        Assert.DoesNotContain(runner.Execute("leave", DeterministicRandom.Shared), f => f is RefusedFact);

        // 3) recover_stranded at current cell:
        Character strandedBorin = runner.State.Roster[0];
        runner.State.Roster.RemoveAt(0);
        runner.State.Stranded.Add(new StrandedCharacter(strandedBorin, runner.State.Area, runner.State.X, runner.State.Y));
        Assert.DoesNotContain(runner.Execute("recover-first", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal([adaId, borinId], runner.State.Party.Select(c => c.EffectiveId).ToArray());
        Assert.Empty(runner.State.Stranded);
        Assert.Contains(runner.Execute("recover-all", DeterministicRandom.Shared), f => f is ScriptRefusedFact);

        // 4) Open vault: vault_deposit_coin (60 gold from party 120 -> party 60, vault 60), over-deposit refusal, vault_withdraw_coin (20 -> vault 40, party 80), over-withdraw refusal, leave:
        Assert.DoesNotContain(runner.Execute("open-vault", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.DoesNotContain(runner.Execute("deposit-coin script 60", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal(60m, VaultDomain.StateOf(runner.State.Domains).Balances["gold"]);
        Assert.Equal(60m, runner.State.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        Assert.Contains(runner.Execute("deposit-coin script 500", DeterministicRandom.Shared), f => f is ScriptRefusedFact);
        Assert.DoesNotContain(runner.Execute("withdraw-coin script 20", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal(40m, VaultDomain.StateOf(runner.State.Domains).Balances["gold"]);
        Assert.Equal(80m, runner.State.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        Assert.Contains(runner.Execute("withdraw-coin script 500", DeterministicRandom.Shared), f => f is ScriptRefusedFact);
        Assert.DoesNotContain(runner.Execute("leave", DeterministicRandom.Shared), f => f is RefusedFact);

        // 5) Open trainer: reclass_character (Ada -> Mage with Arcane Focus, paying 25 gold: party 80 -> 55), leave, save/load round-trip!
        Assert.DoesNotContain(runner.Execute("open-trainer", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.DoesNotContain(runner.Execute("reclass script townops-camp.ada", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Character ada = runner.State.Party[0];
        Assert.Equal("mage", ada.Class?.Id);
        Assert.Contains(ada.Features, f => f.Id == "focus");
        Assert.Equal(55m, runner.State.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));
        Assert.DoesNotContain(runner.Execute("leave", DeterministicRandom.Shared), f => f is RefusedFact);

        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "townops-save.json", set, loadProblems);
        Assert.NotNull(reloaded);
        Assert.Empty(loadProblems);
        Assert.Equal([adaId, borinId], reloaded!.Party.Select(c => c.EffectiveId).ToArray());
        Assert.Equal([coraId], reloaded.Roster.Select(c => c.EffectiveId).ToArray());
        Assert.Equal("mage", reloaded.Party[0].Class?.Id);
        Assert.Equal(40m, VaultDomain.StateOf(reloaded.Domains).Balances["gold"]);
    }

    [Fact]
    public void ReclassPreservesFactsOnListenerRefusal_And_TypedOpsAddressStableIdsAfterReordering()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "townops-edge-rules");
        string campDir = Path.Combine(scratch.Root, "townops-edge-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "townops-edge-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "TownOps Edge Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          {
            "type": "class",
            "id": "fighter",
            "name": "Fighter",
            "levels": [{ "xp": 0, "hp": "10" }]
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "levels": [{ "xp": 0, "hp": "6" }]
          },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["str"],
            "array": [10]
          },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Standard",
            "kind": "experience",
            "experience": "class",
            "reclass": {
              "keep_hp": true,
              "keep_spells": true,
              "cost": "25",
              "currency": "gold"
            }
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "townops-edge-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "TownOps Edge Campaign",
          "provenance": "Test.",
          "requires": [
            { "id": "townops-edge-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/edge.ts"]
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "TownOps Edge Campaign",
            "start": { "area": "town", "entry": "start" },
            "party": { "min": 1, "max": 2 },
            "starting_party": ["p2", "p1"],
            "starting_roster": ["p3"]
          },
          {
            "type": "npc",
            "id": "p1",
            "character": {
              "id": "p1",
              "name": "Ada",
              "race": "townops-edge-rules:human",
              "creation": "townops-edge-rules:standard",
              "levels": [{ "class": "townops-edge-rules:fighter", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": { "gold": 50 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "p2",
            "character": {
              "id": "p2",
              "name": "Borin",
              "race": "townops-edge-rules:human",
              "creation": "townops-edge-rules:standard",
              "levels": [{ "class": "townops-edge-rules:fighter", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": { "gold": 50 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "p3",
            "character": {
              "id": "p3",
              "name": "Cora",
              "race": "townops-edge-rules:human",
              "creation": "townops-edge-rules:standard",
              "levels": [{ "class": "townops-edge-rules:fighter", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": { "gold": 50 },
              "equipment": [],
              "conditions": []
            }
          },
          { "type": "event", "id": "inn", "kind": "tavern", "text": "Inn." },
          { "type": "event", "id": "guild", "kind": "training", "text": "Guild." },
          {
            "type": "area",
            "id": "town",
            "name": "Town",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          }
        ]
        """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "edge.ts"), """
        command("open-tavern", () => { op({ op: "run_event", event: "townops-edge-camp:inn" }); });
        command("open-trainer", () => { op({ op: "run_event", event: "townops-edge-camp:guild" }); });

        // R11992-1: Listener runs a gated command that the open trainer gate refuses.
        on("advancement.class_changed", () => {
          op({ op: "command", line: "equip 1 1" });
        });

        // Use projected party()[0].id ("p2", sitting in slot 1!) for reclass, swap, and remove:
        addCommandForm("reclass", {
          syntax: "reclass first-id",
          description: "Reclass slot-1 member by its projected stable id.",
          gate: "training",
          decide: (words) => words.length === 2 && words[1] === "first-id" ? "take" : "pass",
          run: () => {
            const firstId = party()[0]?.id ?? "";
            op({ op: "reclass_character", member: firstId, class: "townops-edge-rules:mage" });
          }
        });

        addCommandForm("swap", {
          syntax: "swap by-id <memberId> <rosterId>",
          description: "Swap active member by stable id with roster member.",
          gate: "tavern",
          decide: (words) => words.length === 4 && words[1] === "by-id" ? "take" : "pass",
          run: (words) => { op({ op: "roster_swap", member: words[2] ?? "", roster: words[3] ?? "" }); }
        });

        addCommandForm("remove", {
          syntax: "remove by-id <memberId>",
          description: "Remove active member by stable id.",
          gate: "tavern",
          decide: (words) => words.length === 3 && words[1] === "by-id" ? "take" : "pass",
          run: (words) => { op({ op: "roster_remove", member: words[2] ?? "" }); }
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
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 23));
        runner.Begin(DeterministicRandom.Shared);

        // Capture the IDs in their current membership order.
        string borinId = runner.State.Party[0].Id;
        string adaId = runner.State.Party[1].Id;
        string coraId = runner.State.Roster[0].Id;
        Assert.Equal(["townops-edge-camp.p2", "townops-edge-camp.p1"], runner.State.Party.Select(c => c.EffectiveId).ToArray());

        // 1) R11992-1 + R11992-2 on reclass_character:
        //    Calling reclass with party()[0].id ("p2") must reclass slot-1 Borin (NOT slot-2 p1 Ada),
        //    must succeed even though advancement.class_changed triggers a refused nested `equip 1 1`,
        //    and must preserve BOTH ReclassFact and the listener's separate RefusedFact.
        Assert.DoesNotContain(runner.Execute("open-trainer", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        IReadOnlyList<PlayFact> reclassFacts = runner.Execute("reclass first-id", DeterministicRandom.Shared);
        Assert.DoesNotContain(reclassFacts, f => f is ScriptRefusedFact or ScriptFailedFact);
        ReclassFact reclassFact = Assert.Single(reclassFacts.OfType<ReclassFact>());
        Assert.Equal("Borin", reclassFact.Who);
        Assert.Equal("mage", reclassFact.NewClass.Id);
        Assert.Contains(reclassFacts, f => f is RefusedFact);
        Assert.Equal("mage", runner.State.Party[0].Class?.Id);
        Assert.Equal("fighter", runner.State.Party[1].Class?.Id);
        Assert.Equal(75m, runner.State.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));
        Assert.DoesNotContain(runner.Execute("leave", DeterministicRandom.Shared), f => f is RefusedFact);

        // 2) R11992-2 on roster_swap and roster_remove:
        Assert.DoesNotContain(runner.Execute("open-tavern", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);

        // Swap stable ID "p2" (slot 1) with "p3" -> party becomes ["p3", "p1"], roster becomes ["p2"] (NOT swapping slot-2 "p1"!).
        Assert.DoesNotContain(runner.Execute($"swap by-id {borinId} {coraId}", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal([coraId, adaId], runner.State.Party.Select(c => c.EffectiveId).ToArray());
        Assert.Equal([borinId], runner.State.Roster.Select(c => c.EffectiveId).ToArray());

        // Now "p2" is NOT in the active party; calling roster_remove("p2") MUST refuse rather than falling back to slot 2 ("p1")!
        Assert.Contains(runner.Execute($"remove by-id {borinId}", DeterministicRandom.Shared), f => f is ScriptRefusedFact);
        Assert.Equal([coraId, adaId], runner.State.Party.Select(c => c.EffectiveId).ToArray());

        // Calling roster_remove("p1") (currently in slot 2!) removes "p1", leaving ["p3"].
        Assert.DoesNotContain(runner.Execute($"remove by-id {adaId}", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal([coraId], runner.State.Party.Select(c => c.EffectiveId).ToArray());
        Assert.Equal([borinId, adaId], runner.State.Roster.Select(c => c.EffectiveId).ToArray());
    }
}
