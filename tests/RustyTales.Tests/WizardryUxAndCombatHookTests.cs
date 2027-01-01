using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den #13382, #13383, #13384, and #13385:
/// - #13382: Item display names containing literal '/' (e.g. LEATHER/HELM) resolve in equip/unequip/use/drop without failing as invalid place paths.
/// - #13383: Multi-word spell names work in `cast` (with or without `at`/`on` and `--power`) and refusal hints display human-readable `Name (id)` pairs.
/// - #13384: Fled combatants project as `fled` (`escaped: true, defeated: false, portraitState: "fled"`) rather than `defeated` / `dead`.
/// - #13385: `CombatRunner.PublishHookFacts` marks `TraceOnly` hook facts (such as `ScriptOperationFact`) so raw JSON lines stay in traces/verbose logs instead of player-facing combat narration.
/// </summary>
public sealed class WizardryUxAndCombatHookTests
{
    private static CampaignRunner StartCampaign(string campDir, string searchRoot, ulong seed)
    {
        ModuleSet set = ModuleLoader.Load(campDir, [searchRoot], domains: TalesDomains.Default);
        Assert.True(set.Rules is not null && set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campaignDef = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaignDef, CampaignRunner.StartingParty(rules, campaignDef)!, seed: seed);
        return new CampaignRunner(rules, state);
    }

    [Fact]
    public void EquipUnequipUseAndDropMatchItemDisplayNamesContainingSlashWhilePreservingPlaceSyntax()
    {
        using TempModules scratch = new();
        scratch.Module("slash-rules", "ruleset");
        scratch.Write("slash-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "slot", "id": "head", "name": "Head", "kinds": ["helm"] },
              { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["shield"] },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "w7_item_00138", "name": "LEATHER/HELM", "kind": "helm", "cost": 10, "currency": "coin", "weight": 2 },
              { "type": "item", "id": "w7_item_00140", "name": "Pack +1", "kind": "misc", "cost": 12, "currency": "coin", "weight": 1 },
              { "type": "item", "id": "w7_item_00139", "name": "BUCKLER/SHIELD", "kind": "shield", "cost": 15, "currency": "coin", "weight": 3 },
              {
                "type": "item",
                "id": "w7_item_00200",
                "name": "HEAL/SALVE",
                "kind": "consumable",
                "cost": 5,
                "currency": "coin",
                "weight": 1,
                "charges": 2,
                "use": {
                  "operations": [{ "op": "journal_entry", "text": "The salve soothes your cuts." }]
                }
              }
            ]
            """);
        scratch.Module("slash-art", "assets");
        string campDir = scratch.Module("slash-camp", "campaign");
        scratch.Write("slash-camp/module.json", """
            {
              "format": 1,
              "id": "slash-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Slash Item Fixture",
              "requires": [
                { "id": "slash-rules", "version": "^0.1.0" },
                { "id": "slash-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("slash-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "thesus",
                "name": "THESUS",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "slash-rules:fighter", "gain": 20 }], "experience": 0 },
                "belongings": {
                  "pack": [
                    "slash-rules:w7_item_00138",
                    "slash-rules:w7_item_00140",
                    "slash-rules:w7_item_00139",
                    "slash-rules:w7_item_00200"
                  ]
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Slash Test",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["thesus"]
              }
            ]
            """);

        CampaignRunner runner = StartCampaign(campDir, scratch.Root, 17);

        // 1. Equip by display name containing '/' (exact case and case-insensitive unequip).
        IReadOnlyList<PlayFact> equipHelm = runner.Execute("equip THESUS LEATHER/HELM", DeterministicRandom.Shared);
        Assert.DoesNotContain(equipHelm, f => f is RefusedFact);
        Assert.Contains(runner.State.Party[0].Equipment.Copies, c => c.Item.Id == "w7_item_00138");

        IReadOnlyList<PlayFact> unequipHelm = runner.Execute("unequip THESUS leather/helm", DeterministicRandom.Shared);
        Assert.DoesNotContain(unequipHelm, f => f is RefusedFact);
        Assert.DoesNotContain(runner.State.Party[0].Equipment.Copies, c => c.Item.Id == "w7_item_00138");

        // 2. Explicit place syntax still works (`pack/1`, `head`).
        IReadOnlyList<PlayFact> equipByPlace = runner.Execute("equip THESUS pack/1", DeterministicRandom.Shared);
        Assert.DoesNotContain(equipByPlace, f => f is RefusedFact);
        Assert.Single(runner.State.Party[0].Equipment.Copies);

        IReadOnlyList<PlayFact> unequipBySlot = runner.Execute("unequip THESUS head", DeterministicRandom.Shared);
        Assert.DoesNotContain(unequipBySlot, f => f is RefusedFact);
        Assert.Empty(runner.State.Party[0].Equipment.Copies);

        // 3. Use and drop also match item names containing '/', while explicit `pack/1` takes priority over normalized item names like "Pack +1" (#13382 R13382-1).
        IReadOnlyList<PlayFact> useSalve = runner.Execute("use THESUS HEAL/SALVE", DeterministicRandom.Shared);
        Assert.DoesNotContain(useSalve, f => f is RefusedFact);
        Assert.Contains(useSalve, f => f.Describe().Contains("salve soothes", StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<PlayFact> dropCellOne = runner.Execute("drop THESUS pack/1", DeterministicRandom.Shared);
        Assert.DoesNotContain(dropCellOne, f => f is RefusedFact);
        Assert.Contains(dropCellOne, f => f.Describe().Contains("LEATHER/HELM", StringComparison.Ordinal));
        Assert.Contains(runner.Packs.PackOf(runner.State, runner.State.Party[0]).CopyCells, c => c?.Item.Id == "w7_item_00140");

        IReadOnlyList<PlayFact> dropShield = runner.Execute("drop THESUS BUCKLER/SHIELD", DeterministicRandom.Shared);
        Assert.DoesNotContain(dropShield, f => f is RefusedFact);
        Assert.Contains(dropShield, f => f.Describe().Contains("BUCKLER/SHIELD", StringComparison.Ordinal));

        // 4. Non-existent slash token still reports a clear place refusal (not silently accepted).
        IReadOnlyList<PlayFact> badSlash = runner.Execute("equip THESUS bogus/place", DeterministicRandom.Shared);
        Assert.Contains(badSlash.OfType<RefusedFact>(), r => r.Reason.Contains("is not a place", StringComparison.Ordinal));
    }

    [Fact]
    public void CastSupportsMultiWordSpellNamesWithOrWithoutAtAndShowsHumanReadableRefusalHints()
    {
        using TempModules scratch = new();
        scratch.Module("spell-rules", "ruleset");
        scratch.Write("spell-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "wis", "name": "Wisdom", "min": 1, "max": 20, "default": 14 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "sp", "name": "SP", "start": "20", "max": "20" },
              {
                "type": "spell",
                "id": "w7_spell_00078",
                "name": "HEAL WOUNDS",
                "lists": { "priest": 1 },
                "range": "Touch",
                "duration": "Instant",
                "area": "One ally",
                "casting_time": "1 action",
                "description": "Restores hit points to an ally.",
                "cost": { "sp": "1" },
                "power": { "min": 1, "max": 3 },
                "field": {
                  "target": "ally",
                  "operations": [{ "op": "heal", "track": "hp", "amount": "spell.power * 2" }]
                }
              },
              {
                "type": "spell",
                "id": "w7_spell_00079",
                "name": "LAY ON HANDS",
                "lists": { "priest": 1 },
                "range": "Touch",
                "duration": "Instant",
                "area": "One ally",
                "casting_time": "1 action",
                "description": "Restores hit points by touch.",
                "cost": { "sp": "1" },
                "field": {
                  "target": "ally",
                  "operations": [{ "op": "heal", "track": "hp", "amount": "1" }]
                }
              },
              {
                "type": "spell",
                "id": "w7_spell_00080",
                "name": "WARD AT DAWN",
                "lists": { "priest": 1 },
                "range": "Self",
                "duration": "Instant",
                "area": "Caster",
                "casting_time": "1 action",
                "description": "Restores 1 hit point to the caster.",
                "cost": { "sp": "1" },
                "field": {
                  "target": "self",
                  "operations": [{ "op": "heal", "track": "hp", "amount": "1" }]
                }
              },
              {
                "type": "spell",
                "id": "w7_spell_00001",
                "name": "ENERGY BLAST",
                "lists": { "priest": 1 },
                "range": "30 ft",
                "duration": "Instant",
                "area": "One target",
                "casting_time": "1 action",
                "description": "Releases a burst of energy.",
                "cost": { "sp": "1" },
                "field": {
                  "target": "ally",
                  "operations": [{ "op": "heal", "track": "hp", "amount": "1" }]
                }
              },
              {
                "type": "class",
                "id": "priest",
                "name": "Priest",
                "actions": [],
                "levels": [{ "xp": 0, "hp": "20" }]
              }
            ]
            """);
        scratch.Module("spell-art", "assets");
        string campDir = scratch.Module("spell-camp", "campaign");
        scratch.Write("spell-camp/module.json", """
            {
              "format": 1,
              "id": "spell-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Multi-Word Spell Fixture",
              "requires": [
                { "id": "spell-rules", "version": "^0.1.0" },
                { "id": "spell-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("spell-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "nobal",
                "name": "Nobal",
                "vitals": { "tracks": { "hp": { "current": 15, "max": 20 }, "sp": { "current": 20, "max": 20 } } },
                "stats": { "wis": 14 },
                "progression": { "levels": [{ "class": "spell-rules:priest", "gain": 20 }], "experience": 0 },
                "spells": { "known": ["spell-rules:w7_spell_00078", "spell-rules:w7_spell_00079", "spell-rules:w7_spell_00080"] }
              },
              {
                "type": "character",
                "id": "pentas",
                "name": "Pentas",
                "vitals": { "tracks": { "hp": { "current": 5, "max": 20 }, "sp": { "current": 10, "max": 10 } } },
                "stats": { "wis": 10 },
                "progression": { "levels": [{ "class": "spell-rules:priest", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Spell Cast Test",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 2, "max": 2 },
                "starting_party": ["nobal", "pentas"]
              }
            ]
            """);

        CampaignRunner runner = StartCampaign(campDir, scratch.Root, 23);

        // 1. Unquoted multi-word spell name without preposition: `cast nobal heal wounds pentas`.
        IReadOnlyList<PlayFact> bare = runner.Execute("cast nobal heal wounds pentas", DeterministicRandom.Shared);
        Assert.DoesNotContain(bare, f => f is RefusedFact);
        Assert.Equal(7m, runner.State.Party[1].Tracks["hp"].Current);

        // 2. Unquoted multi-word spell name with `at`: `cast nobal heal wounds at pentas`.
        IReadOnlyList<PlayFact> withAt = runner.Execute("cast nobal heal wounds at pentas", DeterministicRandom.Shared);
        Assert.DoesNotContain(withAt, f => f is RefusedFact);
        Assert.Equal(9m, runner.State.Party[1].Tracks["hp"].Current);

        // 3. Unquoted multi-word spell name with `on` and `--power 3`: heals 6 HP.
        IReadOnlyList<PlayFact> withOnPower = runner.Execute("cast nobal heal wounds on pentas --power 3", DeterministicRandom.Shared);
        Assert.DoesNotContain(withOnPower, f => f is RefusedFact);
        Assert.Equal(15m, runner.State.Party[1].Tracks["hp"].Current);

        // 4. Quoted display name and raw spell ID both remain supported.
        IReadOnlyList<PlayFact> quoted = runner.Execute("cast nobal \"heal wounds\" pentas", DeterministicRandom.Shared);
        Assert.DoesNotContain(quoted, f => f is RefusedFact);
        Assert.Equal(17m, runner.State.Party[1].Tracks["hp"].Current);

        IReadOnlyList<PlayFact> byId = runner.Execute("cast 1 w7_spell_00078 2", DeterministicRandom.Shared);
        Assert.DoesNotContain(byId, f => f is RefusedFact);
        Assert.Equal(19m, runner.State.Party[1].Tracks["hp"].Current);

        // 4b. Unquoted spell names containing "on" or "at" resolve longest-prefix first for bare, prepositioned, and omitted targets (#13383 R13383-1).
        runner.State.Party[1].Tracks["hp"].Current = 10m;
        IReadOnlyList<PlayFact> layBare = runner.Execute("cast nobal lay on hands pentas", DeterministicRandom.Shared);
        Assert.DoesNotContain(layBare, f => f is RefusedFact);
        Assert.Equal(11m, runner.State.Party[1].Tracks["hp"].Current);

        IReadOnlyList<PlayFact> layAt = runner.Execute("cast nobal lay on hands at pentas", DeterministicRandom.Shared);
        Assert.DoesNotContain(layAt, f => f is RefusedFact);
        Assert.Equal(12m, runner.State.Party[1].Tracks["hp"].Current);

        IReadOnlyList<PlayFact> layOn = runner.Execute("cast nobal lay on hands on pentas", DeterministicRandom.Shared);
        Assert.DoesNotContain(layOn, f => f is RefusedFact);
        Assert.Equal(13m, runner.State.Party[1].Tracks["hp"].Current);

        IReadOnlyList<PlayFact> wardOmitted = runner.Execute("cast nobal ward at dawn", DeterministicRandom.Shared);
        Assert.DoesNotContain(wardOmitted, f => f is RefusedFact);
        Assert.Equal(16m, runner.State.Party[0].Tracks["hp"].Current);

        // 5. Unknown spell typo reports full attempted spell phrase + human-readable known spells.
        IReadOnlyList<PlayFact> typo = runner.Execute("cast nobal heal wound pentas", DeterministicRandom.Shared);
        RefusedFact typoRefusal = Assert.Single(typo.OfType<RefusedFact>());
        Assert.Contains("There is no spell 'heal wound'", typoRefusal.Reason, StringComparison.Ordinal);
        Assert.Contains("HEAL WOUNDS (w7_spell_00078)", typoRefusal.Reason, StringComparison.Ordinal);

        // 6. Known-in-ruleset but unknown-to-caster spell also lists human-readable spell names.
        IReadOnlyList<PlayFact> unknownToCaster = runner.Execute("cast nobal energy blast pentas", DeterministicRandom.Shared);
        RefusedFact unknownRefusal = Assert.Single(unknownToCaster.OfType<RefusedFact>());
        Assert.Contains("does not know ENERGY BLAST", unknownRefusal.Reason, StringComparison.Ordinal);
        Assert.Contains("HEAL WOUNDS (w7_spell_00078)", unknownRefusal.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void FledCombatantProjectsAsFledNotDefeatedInCliJsonAndSessionProjection()
    {
        using TempModules scratch = new();
        scratch.Module("flee-rules", "ruleset");
        scratch.Write("flee-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "agi", "name": "Agility", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "action", "id": "flee", "name": "Flee", "cost": { "action": 1 }, "target": "self", "always": [{ "op": "flee" }] },
              { "type": "action", "id": "pass", "name": "Wait", "cost": { "action": 1 }, "target": "self", "always": [] },
              { "type": "class", "id": "scout", "name": "Scout", "actions": [{ "action": "flee" }, { "action": "pass" }], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "character",
                "id": "slime",
                "name": "Slime",
                "stats": { "agi": 1 },
                "vitals": { "tracks": { "hp": "30" } },
                "combat": { "xp": 5, "actions": [{ "action": "pass" }] }
              },
              {
                "type": "combat",
                "id": "duel",
                "name": "Duel",
                "initiative": "self.agi",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "round_limit": 10,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "never"
              }
            ]
            """);
        scratch.Module("flee-art", "assets");
        string campDir = scratch.Module("flee-camp", "campaign");
        scratch.Write("flee-camp/module.json", """
            {
              "format": 1,
              "id": "flee-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Flee Projection Fixture",
              "requires": [
                { "id": "flee-rules", "version": "^0.1.0" },
                { "id": "flee-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("flee-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "scout",
                "name": "Scout",
                "stats": { "agi": 18 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "flee-rules:scout", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "character",
                "id": "guard",
                "name": "Guard",
                "stats": { "agi": 12 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "flee-rules:scout", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "encounter",
                "id": "slimes",
                "name": "Slime",
                "members": [{ "character": "flee-rules:slime", "count": 1 }]
              },
              {
                "type": "event",
                "id": "fight_evt",
                "kind": "combat",
                "encounter": "slimes",
                "combat": "flee-rules:duel"
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Flee Test",
                "start": { "area": "hall", "entry": "start" },
                "intro": "fight_evt",
                "party": { "min": 2, "max": 2 },
                "starting_party": ["scout", "guard"]
              }
            ]
            """);

        // 1. CLI JSON projection via `tales play --combat-control manual --json`: Scout flees on turn 1, Guard still fights.
        string inspectScript = Path.Combine(scratch.Root, "inspect.script");
        File.WriteAllText(inspectScript, "combat inspect\n");
        using StringWriter inspectOut = new();
        int inspectExit = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "11", "--combat-control", "manual", "--json", "--script", inspectScript], inspectOut, scratch.Root);
        Assert.True(inspectExit == 0, $"inspectExit={inspectExit}\n{inspectOut}");
        string cliScoutId;
        string cliFleeId;
        using (JsonDocument inspectDoc = JsonDocument.Parse(inspectOut.ToString()))
        {
            JsonElement decision = inspectDoc.RootElement.GetProperty("transcript").EnumerateArray().Last()
                .GetProperty("combat").GetProperty("pendingDecision");
            cliScoutId = decision.GetProperty("actorId").GetString()!;
            cliFleeId = decision.GetProperty("actions").EnumerateArray()
                .Single(a => a.GetProperty("name").GetString() == "Flee")
                .GetProperty("id").GetString()!;
        }

        string scriptFile = Path.Combine(scratch.Root, "flee.script");
        File.WriteAllText(scriptFile, $"combat action {cliScoutId} {cliFleeId} --target {cliScoutId}\n");
        using StringWriter jsonOut = new();
        int exit = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "11", "--combat-control", "manual", "--json", "--script", scriptFile], jsonOut, scratch.Root);
        Assert.True(exit == 0, $"exit={exit}\n{jsonOut}");

        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        JsonElement step = doc.RootElement.GetProperty("transcript").EnumerateArray().Last();
        JsonElement combatants = step.GetProperty("combat").GetProperty("combatants");
        JsonElement scoutJson = combatants.EnumerateArray().Single(c => c.GetProperty("name").GetString() == "Scout");
        JsonElement guardJson = combatants.EnumerateArray().Single(c => c.GetProperty("name").GetString() == "Guard");

        Assert.True(scoutJson.GetProperty("escaped").GetBoolean());
        Assert.False(scoutJson.GetProperty("defeated").GetBoolean());
        Assert.Equal("fled", scoutJson.GetProperty("status").GetString());
        Assert.False(guardJson.GetProperty("escaped").GetBoolean());
        Assert.False(guardJson.GetProperty("defeated").GetBoolean());
        Assert.Equal("standing", guardJson.GetProperty("status").GetString());

        // 2. GameSession + SessionProjection live combat roster projection.
        List<string> packs = new[] { "flee-rules", "flee-art", "flee-camp" }
            .Select(dir => EngineContentTests.Pack(Path.Combine(scratch.Root, dir), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "11" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.Equal(Screen.Combat, session.Screen);
            CombatObservation initial = session.Combat!;
            string scoutId = initial.Combatants.Single(c => c.Name == "Scout").Id;
            Assert.Equal(scoutId, initial.PendingDecision!.ActorId);
            string fleeActionId = initial.PendingDecision.Actions.Single(a => a.Name == "Flee").Id;
            session.CombatAction(engine, new CombatCommand.UseAction(scoutId, fleeActionId, [scoutId]));

            CombatObservation afterFlee = session.Combat!;
            CombatantObservation scoutObs = afterFlee.Combatants.Single(c => c.Name == "Scout");
            Assert.True(scoutObs.Escaped);
            Assert.Equal("fled", scoutObs.Status);

            JsonObject proj = SessionProjection.Build(session);
            JsonObject scoutProj = proj["fight"]!["members"]!.AsArray()
                .OfType<JsonObject>()
                .Single(m => m["name"]!.GetValue<string>() == "Scout");
            Assert.True(scoutProj["escaped"]!.GetValue<bool>());
            Assert.False(scoutProj["defeated"]!.GetValue<bool>());
            Assert.Equal("fled", scoutProj["status"]!.GetValue<string>());
            Assert.Equal("fled", scoutProj["portraitState"]!.GetValue<string>());
        });
    }

    [Fact]
    public void CombatHookSuppressesRawScriptOperationJsonFromPlayerNarrationButKeepsItInTraceAndVerbose()
    {
        using TempModules scratch = new();
        scratch.Module("hook-rules", "ruleset");
        scratch.Write("hook-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "agi", "name": "Agility", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "2" }]
              },
              { "type": "action", "id": "pass", "name": "Wait", "cost": { "action": 1 }, "target": "self", "always": [] },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [{ "action": "strike" }, { "action": "pass" }], "levels": [{ "xp": 0, "hp": "30" }] },
              {
                "type": "character",
                "id": "goblin",
                "name": "Goblin",
                "stats": { "agi": 1 },
                "vitals": { "tracks": { "hp": "20" } },
                "combat": { "xp": 5, "actions": [{ "action": "pass" }] }
              },
              {
                "type": "combat",
                "id": "clash",
                "name": "Clash",
                "initiative": "self.agi",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "schedule": { "mode": "action_slots", "ticks_per_round": 10 },
                "round_seconds": 6,
                "round_limit": 2,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "never"
              }
            ]
            """);
        scratch.Module("hook-art", "assets");
        string campDir = scratch.Module("hook-camp", "campaign");
        scratch.Write("hook-camp/module.json", """
            {
              "format": 1,
              "id": "hook-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Combat Hook Trace Fixture",
              "requires": [
                { "id": "hook-rules", "version": "^0.1.0" },
                { "id": "hook-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/hooks.ts"],
                "state": { "hook_runs": 0 }
              }
            }
            """);
        string hookScript = """
            hook("combat.order", {
              when: (q) => q.side === 0 && q.phase === "execute",
              run: (q, state) => {
                set("hook_runs", state.hook_runs + 1);
                op({ op: "map_set", scope: "campaign", map: "w7_raw", key: "skill.oratory", value: 4 });
                const targetId = q.targets[0]?.id ?? q.actor.id;
                op({ op: "apply", creature: targetId, do: { op: "damage", track: "hook-rules:hp", amount: "2" } });
                say("A hidden ward crackles across the foe!");
                return true as const;
              }
            });
            """;
        scratch.Write("hook-camp/scripts/hooks.ts", hookScript);
        scratch.Write("hook-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "stats": { "agi": 18 },
                "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } },
                "progression": { "levels": [{ "class": "hook-rules:fighter", "gain": 30 }], "experience": 0 }
              },
              {
                "type": "encounter",
                "id": "goblins",
                "name": "Goblin",
                "members": [{ "character": "hook-rules:goblin", "count": 1 }]
              },
              {
                "type": "event",
                "id": "fight_evt",
                "kind": "combat",
                "encounter": "goblins",
                "combat": "hook-rules:clash"
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Combat Hook Test",
                "start": { "area": "hall", "entry": "start" },
                "intro": "fight_evt",
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
        using (StringWriter validateOut = new())
        {
            int valExit = TalesCli.Run(["module", "validate", campDir, "--modules", scratch.Root, "--json"], validateOut, scratch.Root);
            Assert.True(valExit == 0, $"validate failed:\n{validateOut}");
        }

        string scriptFile = Path.Combine(scratch.Root, "hook.script");
        File.WriteAllText(scriptFile, "status\n");

        // 1. Default `tales play` text: player-facing `say(...)` appears, raw `{"op":...}` JSON does NOT.
        using StringWriter quietOut = new();
        int quietExit = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "31", "--script", scriptFile], quietOut, scratch.Root);
        Assert.True(quietExit == 0, $"exit={quietExit}\n{quietOut}");
        string quietText = quietOut.ToString();
        Assert.Contains("A hidden ward crackles across the foe!", quietText, StringComparison.Ordinal);
        Assert.DoesNotContain("\"op\":\"map_set\"", quietText, StringComparison.Ordinal);
        Assert.DoesNotContain("\"op\":\"apply\"", quietText, StringComparison.Ordinal);
        Assert.DoesNotContain("hook_runs is now", quietText, StringComparison.Ordinal);

        // 2. Default `tales play --json`: combat facts exclude TraceOnly script_op / script_state entries.
        using StringWriter quietJsonOut = new();
        int quietJsonExit = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "31", "--json", "--script", scriptFile], quietJsonOut, scratch.Root);
        Assert.Equal(0, quietJsonExit);
        string quietJsonText = quietJsonOut.ToString();
        Assert.Contains("A hidden ward crackles across the foe!", quietJsonText, StringComparison.Ordinal);
        Assert.DoesNotContain("script_operation", quietJsonText, StringComparison.Ordinal);
        Assert.DoesNotContain("map_set", quietJsonText, StringComparison.Ordinal);

        // 3. `tales play --trace`: raw `script_op` trace lines ARE preserved for debugging.
        using StringWriter traceOut = new();
        int traceExit = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "31", "--trace", "--script", scriptFile], traceOut, scratch.Root);
        Assert.Equal(0, traceExit);
        string traceText = traceOut.ToString();
        Assert.Contains("A hidden ward crackles across the foe!", traceText, StringComparison.Ordinal);
        Assert.Contains("\"op\":\"map_set\"", traceText, StringComparison.Ordinal);
        Assert.Contains("\"op\":\"apply\"", traceText, StringComparison.Ordinal);

        // 4. GameSession + SessionProjection: normal journal hides TraceOnly hook facts; VerboseJournal shows them.
        List<string> packs = new[] { "hook-rules", "hook-art", "hook-camp" }
            .Select(dir => EngineContentTests.Pack(Path.Combine(scratch.Root, dir), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "31" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            // In action_slots mode, Hero's combat.order hook executes on Hero's turn; if combat is still open,
            // verify both the raw CombatHookFact flags and the quiet/verbose GameSession & SessionProjection logs.
            if (session.Combat is CombatObservation obs0 && obs0.PendingDecision is CombatDecision decision)
            {
                string goblinId = obs0.Combatants.Single(c => c.Name == "Goblin").Id;
                string strikeId = decision.Actions.Single(a => a.Name == "Strike").Id;
                session.CombatAction(engine, new CombatCommand.UseAction(decision.ActorId, strikeId, [goblinId]));
            }

            Assert.Contains(session.Log, line => line.Contains("A hidden ward crackles across the foe!", StringComparison.Ordinal));
            Assert.DoesNotContain(session.Log, line => line.Contains("\"op\":\"map_set\"", StringComparison.Ordinal) || line.Contains("\"op\":\"apply\"", StringComparison.Ordinal));

            if (session.Combat is CombatObservation liveObs)
            {
                Assert.Contains(liveObs.Facts.OfType<CombatHookFact>(), f => f.HookKind == "script_operation" && f.TraceOnly);
                Assert.Contains(liveObs.Facts.OfType<CombatHookFact>(), f => f.HookKind == "script_said" && !f.TraceOnly);

                JsonObject quietProj = SessionProjection.Build(session);
                List<string> quietFightLog = quietProj["fight"]!["log"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
                Assert.Contains(quietFightLog, line => line.Contains("A hidden ward crackles across the foe!", StringComparison.Ordinal));
                Assert.DoesNotContain(quietFightLog, line => line.Contains("\"op\":\"map_set\"", StringComparison.Ordinal) || line.Contains("\"op\":\"apply\"", StringComparison.Ordinal));

                session.SetVerboseJournal(true);
                JsonObject verboseProj = SessionProjection.Build(session);
                List<string> verboseFightLog = verboseProj["fight"]!["log"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
                Assert.Contains(verboseFightLog, line => line.Contains("\"op\":\"map_set\"", StringComparison.Ordinal));
            }
        });
    }

    [Fact]
    public void LivePlayAndActSuppressRawScriptOperationJsonUntilVerbose()
    {
        using TempModules scratch = new();
        scratch.Module("live-hook-rules", "ruleset");
        scratch.Write("live-hook-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "agi", "name": "Agility", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "2" }]
              },
              { "type": "action", "id": "pass", "name": "Wait", "cost": { "action": 1 }, "target": "self", "always": [] },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [{ "action": "strike" }, { "action": "pass" }], "levels": [{ "xp": 0, "hp": "30" }] },
              {
                "type": "character",
                "id": "goblin",
                "name": "Goblin",
                "stats": { "agi": 1 },
                "vitals": { "tracks": { "hp": "30" } },
                "combat": { "xp": 5, "actions": [{ "action": "pass" }] }
              },
              {
                "type": "combat",
                "id": "clash",
                "name": "Clash",
                "initiative": "self.agi",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "round_limit": 10,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "never"
              }
            ]
            """);
        scratch.Module("live-hook-art", "assets");
        string campDir = scratch.Module("live-hook-camp", "campaign");
        scratch.Write("live-hook-camp/module.json", """
            {
              "format": 1,
              "id": "live-hook-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Live Combat Hook Trace Fixture",
              "requires": [
                { "id": "live-hook-rules", "version": "^0.1.0" },
                { "id": "live-hook-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/hooks.ts"],
                "state": { "hook_runs": 0 }
              }
            }
            """);
        string hookScript = """
            hook("combat.order", {
              when: (q) => q.side === 0 && q.phase === "commit",
              run: (q, state) => {
                set("hook_runs", state.hook_runs + 1);
                op({ op: "map_set", scope: "campaign", map: "w7_raw", key: "skill.oratory", value: 4 });
                const targetId = q.targets[0]?.id ?? q.actor.id;
                op({ op: "apply", creature: targetId, do: { op: "damage", track: "live-hook-rules:hp", amount: "2" } });
                say("A hidden ward crackles across the foe!");
                return true as const;
              }
            });
            """;
        scratch.Write("live-hook-camp/scripts/hooks.ts", hookScript);
        scratch.Write("live-hook-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "stats": { "agi": 18 },
                "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } },
                "progression": { "levels": [{ "class": "live-hook-rules:fighter", "gain": 30 }], "experience": 0 }
              },
              {
                "type": "encounter",
                "id": "goblins",
                "name": "Goblin",
                "members": [{ "character": "live-hook-rules:goblin", "count": 1 }]
              },
              {
                "type": "event",
                "id": "fight_evt",
                "kind": "combat",
                "encounter": "goblins",
                "combat": "live-hook-rules:clash"
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Live Combat Hook Test",
                "start": { "area": "hall", "entry": "start" },
                "intro": "fight_evt",
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
        using (StringWriter validateOut = new())
        {
            int valExit = TalesCli.Run(["module", "validate", campDir, "--modules", scratch.Root, "--json"], validateOut, scratch.Root);
            Assert.True(valExit == 0, $"validate failed:\n{validateOut}");
        }

        List<string> packs = new[] { "live-hook-rules", "live-hook-art", "live-hook-camp" }
            .Select(dir => EngineContentTests.Pack(Path.Combine(scratch.Root, dir), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start(session.Campaigns[0].Id, "31").Succeeded);
            Assert.Equal(Screen.Combat, session.Screen);
            Assert.False(session.VerboseJournal);

            // 1. Quiet `tales live play` (`TalesDebugModule.Play`): keeps ward narration, hides map_set/apply JSON.
            var quietPlay = debug.Play("strike Goblin");
            Assert.True(quietPlay.Succeeded, quietPlay.Message);
            Assert.Contains("A hidden ward crackles across the foe!", quietPlay.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("\"op\":\"map_set\"", quietPlay.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("\"op\":\"apply\"", quietPlay.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("hook_runs is now", quietPlay.Message, StringComparison.Ordinal);

            // 2. Quiet `tales live act` (`TalesDebugModule.Act`): combatLogDelta hides trace-only hook ops.
            CombatObservation obsBeforeAct = session.Combat!;
            string heroId = obsBeforeAct.PendingDecision!.ActorId;
            string goblinId = obsBeforeAct.Combatants.Single(c => c.Name == "Goblin").Id;
            string strikeId = obsBeforeAct.PendingDecision.Actions.Single(a => a.Name == "Strike").Id;
            string actPayload = JsonSerializer.Serialize(new
            {
                action = "combat-action",
                actor = heroId,
                choice = strikeId,
                targets = new[] { goblinId },
            });
            var quietAct = debug.Act(actPayload);
            Assert.True(quietAct.Succeeded, quietAct.Message);
            Assert.Contains("A hidden ward crackles across the foe!", quietAct.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("map_set", quietAct.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("hook_runs is now", quietAct.Message, StringComparison.Ordinal);

            // 3. Verbose journal enabled: both `tales live play` and `tales live act` retain map_set and apply ops.
            session.SetVerboseJournal(true);

            var verbosePlay = debug.Play("strike Goblin");
            Assert.True(verbosePlay.Succeeded, verbosePlay.Message);
            Assert.Contains("A hidden ward crackles across the foe!", verbosePlay.Message, StringComparison.Ordinal);
            Assert.Contains("\"op\":\"map_set\"", verbosePlay.Message, StringComparison.Ordinal);
            Assert.Contains("\"op\":\"apply\"", verbosePlay.Message, StringComparison.Ordinal);

            var verboseAct = debug.Act(actPayload);
            Assert.True(verboseAct.Succeeded, verboseAct.Message);
            Assert.Contains("map_set", verboseAct.Message, StringComparison.Ordinal);
            Assert.Contains("apply", verboseAct.Message, StringComparison.Ordinal);
        });
    }
}
