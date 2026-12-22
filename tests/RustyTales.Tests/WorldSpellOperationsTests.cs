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

namespace RustyTales.Tests;

/// <summary>
/// Generic world/object/door/trap/actor/item operations for spells (#11687):
/// - set_lock (lock/unlock doors & objects)
/// - detect_trap / set_trap / disarm_trap (and trap springing on door open)
/// - set_object_state (ignite/douse), move_object (telekinesis), set_object_visibility (vanish/reappear)
/// - transfer_item (pickpocket), copy_item (clone), enchant_item (enchant/charges/upgrade)
/// - range & LOS enforcement with refusals + save/load persistence
/// </summary>
public sealed class WorldSpellOperationsTests
{
    [Fact]
    public void LockAndUnlockDoor_RespectsRangeAndLos_AndPersistsAcrossSaveLoad()
    {
        using TempModules scratch = new();
        string campDir = WriteWorldSpellCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set, out Character mage);

        // Stand at (0,0) facing east: locked door 'gate' is between (0,0) and (1,0).
        // First, check a distant door 'far_gate' at (3,0) east -> out of range for range-1 lock_spell!
        List<PlayFact> outOfRange = runner.Execute("cast 1 lock_spell at far_gate", DeterministicRandom.Shared);
        Assert.Contains(outOfRange, f => f is RefusedFact r && r.Reason.Contains("out of range", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(20m, mage.Tracks["mp"].Current ?? 20m); // MP not spent on refusal!

        // Check LOS refusal: crate 'hidden_behind_wall' sits at (0,1) behind a solid wall from (0,0)!
        List<PlayFact> noLos = runner.Execute("cast 1 ignite at wall_brazier", DeterministicRandom.Shared);
        Assert.Contains(noLos, f => f is RefusedFact r && r.Reason.Contains("line of sight", StringComparison.OrdinalIgnoreCase));

        // Adjacent locked door 'gate' cannot be opened initially.
        List<PlayFact> blockedOpen = runner.Execute("open east", DeterministicRandom.Shared);
        Assert.Contains(blockedOpen, f => f is RefusedFact r && r.Reason.Contains("locked", StringComparison.OrdinalIgnoreCase));

        // Cast Unlock Magic on gate!
        List<PlayFact> unlocked = runner.Execute("cast 1 unlock_magic at gate", DeterministicRandom.Shared);
        Assert.DoesNotContain(unlocked, f => f is RefusedFact);
        Assert.Contains(unlocked, f => f is TextFact t && t.Text.Contains("clicks open", StringComparison.OrdinalIgnoreCase));

        // Save and reload BEFORE opening -> door must stay unlocked!
        CampaignRunner reloaded = SaveAndReload(runner, set);
        List<PlayFact> opened = reloaded.Execute("open east", DeterministicRandom.Shared);
        Assert.Contains(opened, f => f is DoorFact { Opened: true });

        // Now re-lock the door with Lock spell!
        List<PlayFact> relocked = reloaded.Execute("cast 1 lock_spell at gate", DeterministicRandom.Shared);
        Assert.DoesNotContain(relocked, f => f is RefusedFact);
        Assert.Contains(relocked, f => f is TextFact t && t.Text.Contains("locks tightly", StringComparison.OrdinalIgnoreCase));

        // Save and reload again -> door is closed and locked again!
        CampaignRunner reloaded2 = SaveAndReload(reloaded, set);
        List<PlayFact> blockedAgain = reloaded2.Execute("open east", DeterministicRandom.Shared);
        Assert.Contains(blockedAgain, f => f is RefusedFact r && r.Reason.Contains("locked", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DetectDisarmAndSetTrap_WorkOnDoorsAndObjects_AndPersistAcrossSaveLoad()
    {
        using TempModules scratch = new();
        string campDir = WriteWorldSpellCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set, out _);

        // Detect Trap scans nearby doors and objects: finds authored trap on 'gate' and 'chest'!
        List<PlayFact> detected = runner.Execute("cast 1 detect_trap", DeterministicRandom.Shared);
        Assert.Contains(detected, f => f is TextFact t && t.Text.Contains("gate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(detected, f => f is TextFact t && t.Text.Contains("Iron Chest", StringComparison.OrdinalIgnoreCase));

        // Disarm the trap on 'gate' and unlock it, save/reload, then open it -> takes 0 trap damage!
        runner.Execute("cast 1 untrap at gate", DeterministicRandom.Shared);
        runner.Execute("cast 1 unlock_magic at gate", DeterministicRandom.Shared);

        CampaignRunner reloaded = SaveAndReload(runner, set);
        decimal hpBefore = reloaded.State.Party[0].Tracks["hit_points"].Current ?? 30m;
        List<PlayFact> safeOpen = reloaded.Execute("open east", DeterministicRandom.Shared);
        Assert.Contains(safeOpen, f => f is DoorFact { Opened: true });
        Assert.Equal(hpBefore, reloaded.State.Party[0].Tracks["hit_points"].Current ?? 30m);

        // Now arm a brand new trap on 'gate', re-lock & unlock it (so it's closed & unlocked), save/reload, then open -> trap springs!
        reloaded.Execute("cast 1 trap_spell at gate", DeterministicRandom.Shared);
        reloaded.Execute("cast 1 lock_spell at gate", DeterministicRandom.Shared);
        reloaded.Execute("cast 1 unlock_magic at gate", DeterministicRandom.Shared);
        CampaignRunner reloaded2 = SaveAndReload(reloaded, set);

        List<PlayFact> sprung = reloaded2.Execute("open east", DeterministicRandom.Shared);
        Assert.Contains(sprung, f => f is TextFact t && t.Text.Contains("snare", StringComparison.OrdinalIgnoreCase));
        Assert.True((reloaded2.State.Party[0].Tracks["hit_points"].Current ?? 30m) < hpBefore);
    }

    [Fact]
    public void IgniteDouse_MoveObject_AndVanishReappear_PersistAcrossSaveLoad()
    {
        using TempModules scratch = new();
        string campDir = WriteWorldSpellCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set, out _);
        // Open gate and step to (1,0) so we have clear LOS down the east hall (1,0)-(2,0)-(3,0).
        runner.Execute("cast 1 untrap at gate", DeterministicRandom.Shared);
        runner.Execute("cast 1 unlock_magic at gate", DeterministicRandom.Shared);
        runner.Execute("open east", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(1, runner.State.X);

        // 1. Ignite and Douse the brazier at (2,0).
        string brazierKey = "world-camp:hall@brazier";
        runner.Execute("cast 1 ignite at brazier", DeterministicRandom.Shared);
        Assert.Equal(true, runner.State.Features.ObjectStates[brazierKey].Lit);

        CampaignRunner reloaded = SaveAndReload(runner, set);
        Assert.Equal(true, reloaded.State.Features.ObjectStates[brazierKey].Lit);

        reloaded.Execute("cast 1 douse at brazier", DeterministicRandom.Shared);
        Assert.Equal(false, reloaded.State.Features.ObjectStates[brazierKey].Lit);

        // 2. Telekinesis pulls crate from (3,0) -> (2,0) toward party at (1,0)!
        List<PlayFact> moved = reloaded.Execute("cast 1 telekinesis at crate", DeterministicRandom.Shared);
        Assert.DoesNotContain(moved, f => f is RefusedFact);
        Assert.Equal(2, reloaded.State.Features.ObjectStates["world-camp:hall@crate"].X);
        Assert.Equal(0, reloaded.State.Features.ObjectStates["world-camp:hall@crate"].Y);

        // Immovable pillar refuses Telekinesis.
        List<PlayFact> immovable = reloaded.Execute("cast 1 telekinesis at pillar", DeterministicRandom.Shared);
        Assert.Contains(immovable, f => f is RefusedFact r && r.Reason.Contains("cannot be moved", StringComparison.OrdinalIgnoreCase));

        // 3. Vanish hides crate from VisibleObjects(), Reappear brings it back, persists across save/load!
        Assert.Contains(reloaded.AreaObjects.VisibleObjects(), obj => obj.Id == "crate");
        reloaded.Execute("cast 1 vanish at crate", DeterministicRandom.Shared);
        Assert.DoesNotContain(reloaded.AreaObjects.VisibleObjects(), obj => obj.Id == "crate");

        CampaignRunner reloaded2 = SaveAndReload(reloaded, set);
        Assert.DoesNotContain(reloaded2.AreaObjects.VisibleObjects(), obj => obj.Id == "crate");
        Assert.Equal(2, reloaded2.State.Features.ObjectStates["world-camp:hall@crate"].X);

        reloaded2.Execute("cast 1 reappear at crate", DeterministicRandom.Shared);
        Assert.Contains(reloaded2.AreaObjects.VisibleObjects(), obj => obj.Id == "crate");
    }

    /// <summary>A spell cast on an object runs the same operation as a list that names the object (#12072).</summary>
    [Theory]
    [InlineData("mark", false)]
    [InlineData("swing", true)]
    [InlineData("drag", false)]
    [InlineData("send", false)]
    [InlineData("haul", false)]
    [InlineData("cram", true)]
    public void ASpellOnAnObject_DoesWhatTheOperationNamingItDoes(string operation, bool refused)
    {
        using TempModules scratch = new();
        ModuleSet set = ModuleLoader.Load(WriteWorldSpellCampaign(scratch), [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        (string? Refusal, string Crate) cast = Run(runner => runner.Execute($"cast 1 {operation} at crate", DeterministicRandom.Shared));
        (string? Refusal, string Crate) named = Run(runner => runner.RunEvent(set.Rules!.Find(DefinitionTypes.Event, $"world-camp:{operation}", out _)!, DeterministicRandom.Shared));

        Assert.Equal(named, cast);
        Assert.Equal(refused, cast.Refusal is not null);

        (string? Refusal, string Crate) Run(Func<CampaignRunner, List<PlayFact>> act)
        {
            CampaignRunner runner = StartRunner(set, out _);
            runner.Execute("cast 1 untrap at gate", DeterministicRandom.Shared);
            runner.Execute("cast 1 unlock_magic at gate", DeterministicRandom.Shared);
            runner.Execute("open east", DeterministicRandom.Shared);
            runner.Execute("east", DeterministicRandom.Shared);
            List<PlayFact> facts = act(runner);
            BoardObject crate = runner.Board.Find(runner.State.Area, "crate")!;
            return (facts.OfType<RefusedFact>().FirstOrDefault()?.Reason, $"[{crate.X}, {crate.Y}] {string.Join(' ', crate.Tags)}");
        }
    }

    [Fact]
    public void PickpocketTransfer_CopyItem_AndEnchantItem_WorkAndPersist()
    {
        using TempModules scratch = new();
        string campDir = WriteWorldSpellCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set, out _);

        // 1. Pickpocket merchant at (0,0): transfers silver_ring once and persists taken state across save/load.
        Assert.DoesNotContain(runner.State.CarriedItems, item => item.Id == "silver_ring");
        List<PlayFact> stolen = runner.Execute("cast 1 pickpocket at merchant", DeterministicRandom.Shared);
        Assert.Contains(stolen, f => f is TextFact t && t.Text.Contains("Silver Ring", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(runner.State.CarriedItems, item => item.Id == "silver_ring");

        CampaignRunner reloaded = SaveAndReload(runner, set);
        List<PlayFact> secondSteal = reloaded.Execute("cast 1 pickpocket at merchant", DeterministicRandom.Shared);
        Assert.Contains(secondSteal, f => f is TextFact t && t.Text.Contains("no matching item to transfer", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, reloaded.State.CarriedItems.Count(item => item.Id == "silver_ring"));

        // 2. Clone copies the carried Silver Ring!
        List<PlayFact> cloned = reloaded.Execute("cast 1 clone_item at silver_ring", DeterministicRandom.Shared);
        Assert.DoesNotContain(cloned, f => f is RefusedFact);
        Assert.Equal(2, reloaded.State.CarriedItems.Count(item => item.Id == "silver_ring"));

        // 3. Enchant upgrades the carried Iron Wand into Runed Wand and adds 3 charges!
        Definition ironWand = set.Rules!.OfType(DefinitionTypes.Item).Single(i => i.Id == "iron_wand");
        reloaded.State.Inventory.Add(ItemCopy.Default(ironWand));
        List<PlayFact> enchanted = reloaded.Execute("cast 1 enchant_wand at iron_wand", DeterministicRandom.Shared);
        Assert.DoesNotContain(enchanted, f => f is RefusedFact);
        ItemCopy upgraded = reloaded.State.Inventory.Copies.Single(c => c.Item.Id == "runed_wand");
        Assert.Equal(5m, upgraded.State[ItemStates.Charges].Number); // 2 base + 3 charges_delta
    }

    [Fact]
    public void Schema_DocumentsWorldSpellOperations()
    {
        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "operations"], output, Rules.RepositoryRoot));
        string text = output.ToString();
        foreach (string op in new[]
        {
            "set_lock", "detect_trap", "set_trap", "disarm_trap",
            "set_object_state", "move_object", "set_object_visibility",
            "transfer_item", "copy_item", "enchant_item",
        })
        {
            Assert.Contains(op, text, StringComparison.Ordinal);
        }
    }

    private static CampaignRunner StartRunner(ModuleSet set, out Character mage)
    {
        RuleSet rules = set.Rules!;
        Definition campaignDef = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition creationDef = rules.OfType(DefinitionTypes.CharacterCreation).Single();
        mage = new Character
        {
            Name = "Mage",
            Modules = [],
            Race = null,
            Creation = creationDef,
        };
        mage.Levels.Add(new LevelTaken(heroClass, 30, []));
        mage.Attributes["int"] = 16;
        mage.Tracks["hit_points"] = new TrackValue { Current = 30, Max = 30 };
        mage.Tracks["mp"] = new TrackValue { Current = 20, Max = 20 };
        foreach (Definition spell in rules.OfType(DefinitionTypes.Spell))
        {
            mage.Spells.Add(spell);
        }

        CampaignState state = CampaignRunner.NewState(rules, campaignDef, [mage], seed: 61);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static CampaignRunner SaveAndReload(CampaignRunner runner, ModuleSet set)
    {
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(saveJson)), "world.json", set, problems);
        Assert.True(loaded is not null && problems.Count == 0, string.Join(Environment.NewLine, problems.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        return new CampaignRunner(set.Rules!, loaded!);
    }

    private static string WriteWorldSpellCampaign(TempModules scratch)
    {
        scratch.Module("world-rules", "ruleset");
        scratch.Write("world-rules/stats.json", """
            [
              { "type": "attribute", "id": "int", "name": "Intelligence", "min": 3, "max": 20, "default": 10 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "track", "id": "hit_points", "name": "Hit Points", "min": 0, "max": "30" },
              { "type": "track", "id": "mp", "name": "Mana", "min": 0, "max": "20" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": [ "int" ], "method": "roll", "attribute_roll": "10" }
            ]
            """);
        scratch.Write("world-rules/classes.json", """
            [
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "levels": [ { "xp": 0 } ]
              }
            ]
            """);
        scratch.Write("world-rules/items.json", """
            [
              { "type": "item", "id": "silver_ring", "name": "Silver Ring", "kind": "treasure", "cost": 10, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "iron_key", "name": "Iron Key", "kind": "key", "cost": 1, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "iron_wand", "name": "Iron Wand", "kind": "wand", "cost": 25, "currency": "gp", "weight": 1, "charges": 2, "use": { "target": "self", "text": "Sparks fly." } },
              { "type": "item", "id": "runed_wand", "name": "Runed Wand", "kind": "wand", "cost": 50, "currency": "gp", "weight": 1, "charges": 2, "use": { "target": "self", "text": "Arcane sparks fly." } }
            ]
            """);
        scratch.Write("world-rules/spells.json", """
            [
              {
                "type": "spell", "id": "unlock_magic", "name": "Unlock Magic", "lists": { "mage": 1 },
                "range": "2", "duration": "instant", "area": "1 door", "casting_time": "1",
                "cost": { "mp": "1" },
                "field": { "target": "door", "range": "2", "operations": [ { "op": "set_lock", "locked": false } ] },
                "description": "Unlocks a door."
              },
              {
                "type": "spell", "id": "lock_spell", "name": "Lock", "lists": { "mage": 1 },
                "range": "1", "duration": "instant", "area": "1 door", "casting_time": "1",
                "cost": { "mp": "1" },
                "field": { "target": "door", "range": "1", "operations": [ { "op": "set_lock", "locked": true } ] },
                "description": "Locks a door."
              },
              {
                "type": "spell", "id": "detect_trap", "name": "Detect Trap", "lists": { "mage": 1 },
                "range": "3", "duration": "instant", "area": "radius 3", "casting_time": "1",
                "field": { "target": "none", "operations": [ { "op": "detect_trap", "radius": "3" } ] },
                "description": "Detects traps nearby."
              },
              {
                "type": "spell", "id": "untrap", "name": "Untrap", "lists": { "mage": 1 },
                "range": "2", "duration": "instant", "area": "1 target", "casting_time": "1",
                "field": { "target": "world", "range": "2", "operations": [ { "op": "disarm_trap" } ] },
                "description": "Disarms a trap."
              },
              {
                "type": "spell", "id": "trap_spell", "name": "Trap", "lists": { "mage": 1 },
                "range": "2", "duration": "instant", "area": "1 target", "casting_time": "1",
                "field": { "target": "world", "range": "2", "operations": [ { "op": "set_trap", "damage": "5", "track": "hit_points", "text": "A magical snare snaps!" } ] },
                "description": "Arms a trap."
              },
              {
                "type": "spell", "id": "ignite", "name": "Ignite", "lists": { "mage": 1 },
                "range": "3", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "3", "operations": [ { "op": "set_object_state", "state": "lit", "value": "true" } ] },
                "description": "Ignites a flame."
              },
              {
                "type": "spell", "id": "douse", "name": "Douse", "lists": { "mage": 1 },
                "range": "3", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "3", "operations": [ { "op": "set_object_state", "state": "lit", "value": "false" } ] },
                "description": "Extinguishes a flame."
              },
              {
                "type": "spell", "id": "mark", "name": "Mark", "lists": { "mage": 1 },
                "range": "4", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "4", "operations": [ { "op": "set_object_state", "add_tag": "marked" } ] },
                "description": "Acts on an object."
              },
              {
                "type": "spell", "id": "swing", "name": "Swing", "lists": { "mage": 1 },
                "range": "4", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "4", "operations": [ { "op": "move_object", "direction": "right" } ] },
                "description": "Acts on an object."
              },
              {
                "type": "spell", "id": "drag", "name": "Drag", "lists": { "mage": 1 },
                "range": "4", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "4", "operations": [ { "op": "move_object", "direction": "back" } ] },
                "description": "Acts on an object."
              },
              {
                "type": "spell", "id": "send", "name": "Send", "lists": { "mage": 1 },
                "range": "4", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "4", "operations": [ { "op": "move_object", "at": [1, 1] } ] },
                "description": "Acts on an object."
              },
              {
                "type": "spell", "id": "haul", "name": "Haul", "lists": { "mage": 1 },
                "range": "4", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "4", "operations": [ { "op": "move_object", "direction": "toward", "steps": "5" } ] },
                "description": "Acts on an object."
              },
              {
                "type": "spell", "id": "cram", "name": "Cram", "lists": { "mage": 1 },
                "range": "4", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "4", "operations": [ { "op": "move_object", "at": [1, 0] } ] },
                "description": "Acts on an object."
              },
              {
                "type": "spell", "id": "telekinesis", "name": "Telekinesis", "lists": { "mage": 1 },
                "range": "4", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "4", "operations": [ { "op": "move_object", "direction": "toward", "steps": "1" } ] },
                "description": "Pulls an object closer."
              },
              {
                "type": "spell", "id": "vanish", "name": "Vanish", "lists": { "mage": 1 },
                "range": "3", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "3", "operations": [ { "op": "set_object_visibility", "action": "remove" } ] },
                "description": "Removes an object."
              },
              {
                "type": "spell", "id": "reappear", "name": "Reappear", "lists": { "mage": 1 },
                "range": "3", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "3", "operations": [ { "op": "set_object_visibility", "action": "reveal" } ] },
                "description": "Restores a vanished object."
              },
              {
                "type": "spell", "id": "pickpocket", "name": "Pickpocket", "lists": { "mage": 1 },
                "range": "2", "duration": "instant", "area": "1 actor", "casting_time": "1",
                "field": { "target": "character", "range": "2", "operations": [ { "op": "transfer_item" } ] },
                "description": "Lifts an item from a creature."
              },
              {
                "type": "spell", "id": "clone_item", "name": "Clone", "lists": { "mage": 1 },
                "range": "touch", "duration": "instant", "area": "1 item", "casting_time": "1",
                "field": { "target": "item", "operations": [ { "op": "copy_item", "count": "1" } ] },
                "description": "Duplicates a carried item."
              },
              {
                "type": "spell", "id": "enchant_wand", "name": "Enchant", "lists": { "mage": 1 },
                "range": "touch", "duration": "instant", "area": "1 item", "casting_time": "1",
                "field": { "target": "item", "operations": [ { "op": "enchant_item", "to_item": "runed_wand", "charges_delta": "3" } ] },
                "description": "Upgrades a wand and adds charges."
              }
            ]
            """);

        scratch.Module("world-art", "assets");
        scratch.Write("world-art/assets.json", """
            [
              { "type": "asset", "id": "npc_sprite", "media": "sheet", "file": "npc.png", "frame_size": [4, 4], "faces": "right", "height": 1.6 }
            ]
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "world-art", "npc.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAYAAACp8Z5+AAAAD0lEQVR4nGP4jwYYSBcAAHg8P8FY7imoAAAAAElFTkSuQmCC"));

        string campDir = scratch.Module("world-camp", "campaign", requires: """{ "id": "world-rules", "version": "^0.1.0" }, { "id": "world-art", "version": "^0.1.0" }""");
        scratch.Write("world-camp/campaign.json", """
            [
              {
                "type": "campaign",
                "id": "probe",
                "name": "World Spell Probe",
                "party": { "min": 1, "max": 4 },
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);
        scratch.Write("world-camp/events.json", """
            [
              { "type": "event", "id": "greet", "kind": "text", "text": "Hello traveler." },
              { "type": "event", "id": "mark", "kind": "effect", "member": 1, "operations": [ { "op": "set_object_state", "object": "crate", "add_tag": "marked" } ] },
              { "type": "event", "id": "swing", "kind": "effect", "member": 1, "operations": [ { "op": "move_object", "object": "crate", "direction": "right" } ] },
              { "type": "event", "id": "drag", "kind": "effect", "member": 1, "operations": [ { "op": "move_object", "object": "crate", "direction": "back" } ] },
              { "type": "event", "id": "send", "kind": "effect", "member": 1, "operations": [ { "op": "move_object", "object": "crate", "at": [1, 1] } ] },
              { "type": "event", "id": "haul", "kind": "effect", "member": 1, "operations": [ { "op": "move_object", "object": "crate", "direction": "toward", "steps": "5" } ] },
              { "type": "event", "id": "cram", "kind": "effect", "member": 1, "operations": [ { "op": "move_object", "object": "crate", "at": [1, 0] } ] }
            ]
            """);
        scratch.Write("world-camp/areas.json", """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Grand Hall",
                "map": [
                  "+--+--+--+--+--+",
                  "|  D        D  |",
                  "+--+  +--+--+--+",
                  "|  |           |",
                  "+--+--+--+--+--+"
                ],
                "entries": {
                  "start": { "at": [0, 0], "facing": "east" }
                },
                "doors": [
                  {
                    "id": "gate",
                    "at": [0, 0],
                    "facing": "east",
                    "locked": true,
                    "key": "world-rules:iron_key",
                    "trap": { "damage": "6", "track": "world-rules:hit_points", "text": "A poison needle pricks you!" }
                  },
                  {
                    "id": "far_gate",
                    "at": [3, 0],
                    "facing": "east",
                    "locked": true,
                    "key": "world-rules:iron_key"
                  }
                ],
                "objects": [
                  {
                    "id": "chest",
                    "name": "Iron Chest",
                    "at": [0, 0],
                    "locked": true,
                    "trap": { "damage": "4", "text": "The chest lid snaps!" }
                  },
                  {
                    "id": "brazier",
                    "name": "Brass Brazier",
                    "at": [2, 0],
                    "lit": false
                  },
                  {
                    "id": "crate",
                    "name": "Wooden Crate",
                    "at": [3, 0],
                    "movable": true
                  },
                  {
                    "id": "pillar",
                    "name": "Stone Pillar",
                    "at": [2, 0],
                    "movable": false
                  },
                  {
                    "id": "wall_brazier",
                    "name": "Hidden Brazier",
                    "at": [0, 1],
                    "lit": false
                  }
                ],
                "characters": [
                  {
                    "id": "merchant",
                    "name": "Merchant",
                    "position": { "at": [0, 0] },
                    "look": { "sprite": "world-art:npc_sprite" },
                    "services": { "talk": "greet" },
                    "belongings": { "pack": [ "world-rules:silver_ring" ] }
                  }
                ]
              }
            ]
            """);
        return campDir;
    }
}
